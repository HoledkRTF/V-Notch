//! Audio matching job: capture loopback audio, fetch a studio reference track, align both.
//!
//! The job starts a dedicated WASAPI loopback capture, downloads and decodes the
//! matching `YouTube Music` studio track through Media Foundation, then compares
//! band-energy envelopes. The result is sent as [`MediaEvent::AudioAlignCompleted`].

use std::collections::HashMap;
use std::sync::{Arc, OnceLock};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use parking_lot::Mutex;
use serde::Deserialize;
use serde_json::Value;
use tokio::task::spawn_blocking;
use vnotch_core::VnCoreError;
use vnotch_core::audio::dsp::decode_sample;
use vnotch_core::audio::stream::LoopbackFormat;
use vnotch_core::lyrics::audio_align::{
    AlignmentMatch, BandFeatures, align_audio_features, extract_band_features,
};
use vnotch_core::lyrics::provider_scrapers::{LyricsLookupMeta, extract_ytm_search_video_id};

use super::http_shared::{
    MAX_TEXT_RESPONSE_BYTES, MediaEvent, http_client, next_job_id, read_limited_bytes, runtime,
};
use super::lyrics_providers::LyricsSessionHost;
use crate::events::EventQueue;
use crate::sys::m07::loopback::{LegacyCallbacks, start_loopback, stop_loopback};
use crate::sys::m07::sfx::decode_media_foundation_pcm_raw;

const CAPTURE_SECONDS: u64 = 30;
/// Try to finish before the full capture with a stricter confidence gate.
const EARLY_CHECK_SECONDS: [u64; 2] = [17, 23];
const EARLY_MIN_CONFIDENCE: f32 = 0.75;
const MAX_CAPTURE_BYTES: usize = 32 * 1024 * 1024;
const MAX_AUDIO_DOWNLOAD_BYTES: usize = 16 * 1024 * 1024;
const MAX_DECODED_PCM_BYTES: usize = 128 * 1024 * 1024;
const MAX_REFERENCE_CACHE: usize = 8;
const YTM_SEARCH_PARAMS: &str = "EgWKAQIIAWoKEAkQBRAKEAMQBA%3D%3D";
const YTM_CLIENT_VERSION: &str = "1.20261213.16.00";
const VISIONOS_UA: &str = "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";
const VISIONOS_CLIENT_NAME: &str = "101";
const VISIONOS_CLIENT_VERSION: &str = "1.02";

/// Request JSON accepted by `vn_lyrics_audio_align_async`.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct AudioAlignRequest {
    #[serde(default)]
    video_id: String,
    #[serde(default)]
    track_key: String,
    #[serde(default)]
    title: String,
    #[serde(default)]
    artist: String,
    #[serde(default)]
    duration_seconds: i64,
    #[serde(default)]
    playback_position_sec: f64,
    /// SMTC `source_app_id` of the media app, used to pick the render endpoint
    /// that carries its audio (per-app routing may differ from the default device).
    #[serde(default)]
    source_app_id: String,
    #[serde(default = "default_playback_rate")]
    playback_rate: f64,
}

const fn default_playback_rate() -> f64 {
    1.0
}

fn compute_effective_intercept(
    req_pos_sec: f64,
    playback_rate: f64,
    capture_delay_ms: u64,
    speed: f64,
    shift_sec: f64,
) -> (f64, f64) {
    let rate = if playback_rate.is_finite() && playback_rate > 0.0 {
        playback_rate
    } else {
        1.0
    };
    let effective_pos = req_pos_sec + (capture_delay_ms as f64 / 1000.0) * rate;
    (effective_pos, shift_sec - speed * effective_pos)
}

struct CaptureBuffer {
    raw: Mutex<Vec<u8>>,
    started_at: std::time::Instant,
    started_wall_unix_ms: u64,
    first_packet_delay_ms: Mutex<Option<u64>>,
    first_audible_delay_ms: Mutex<Option<u64>>,
    last_packet_delay_ms: Mutex<u64>,
}

static CAPTURES: OnceLock<Mutex<HashMap<i64, Arc<CaptureBuffer>>>> = OnceLock::new();
static REFERENCE_CACHE: OnceLock<Mutex<HashMap<String, (String, Arc<BandFeatures>)>>> =
    OnceLock::new();
static AUDIO_DOWNLOAD_CLIENT: OnceLock<reqwest::Client> = OnceLock::new();

fn captures() -> &'static Mutex<HashMap<i64, Arc<CaptureBuffer>>> {
    CAPTURES.get_or_init(|| Mutex::new(HashMap::new()))
}

fn reference_cache() -> &'static Mutex<HashMap<String, (String, Arc<BandFeatures>)>> {
    REFERENCE_CACHE.get_or_init(|| Mutex::new(HashMap::new()))
}

unsafe extern "system" fn capture_on_data(context: i64, data: *const u8, len: i32) {
    if data.is_null() || len <= 0 {
        return;
    }
    let Some(buffer) = captures().lock().get(&context).cloned() else {
        return;
    };
    let bytes = unsafe { std::slice::from_raw_parts(data, usize::try_from(len).unwrap_or(0)) };
    let elapsed_ms = u64::try_from(buffer.started_at.elapsed().as_millis()).unwrap_or(u64::MAX);
    *buffer.last_packet_delay_ms.lock() = elapsed_ms;
    {
        let mut first = buffer.first_packet_delay_ms.lock();
        if first.is_none() {
            *first = Some(elapsed_ms);
        }
    }
    if bytes.iter().any(|&b| b != 0) {
        let mut first_audible = buffer.first_audible_delay_ms.lock();
        if first_audible.is_none() {
            *first_audible = Some(elapsed_ms);
        }
    }
    let mut raw = buffer.raw.lock();
    if raw.len() < MAX_CAPTURE_BYTES {
        let take = (MAX_CAPTURE_BYTES - raw.len()).min(bytes.len());
        raw.extend_from_slice(&bytes[..take]);
    }
}

/// Schedules an audio alignment job on `host`, returning its monotonic job ID.
///
/// # Errors
/// Returns [`VnCoreError::InvalidArg`] when the request JSON or required fields are invalid.
pub(crate) fn start_audio_align_async(
    host: &Arc<LyricsSessionHost>,
    req_json: &[u8],
) -> Result<u64, VnCoreError> {
    let started_at = std::time::Instant::now();
    let started_wall_unix_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX));
    let req: AudioAlignRequest = serde_json::from_slice(req_json)
        .map_err(|_| VnCoreError::InvalidArg("invalid audio align request JSON"))?;
    if req.video_id.trim().is_empty() {
        return Err(VnCoreError::InvalidArg("audio align video id must not be empty"));
    }
    let job_id = next_job_id();
    let queue = Arc::clone(host.queue());
    let rt = runtime()?;
    rt.spawn(async move {
        run_audio_align(job_id, req, started_at, started_wall_unix_ms, queue).await;
    });
    Ok(job_id)
}

async fn run_audio_align(
    job_id: u64,
    req: AudioAlignRequest,
    started_at: std::time::Instant,
    started_wall_unix_ms: u64,
    queue: Arc<EventQueue<MediaEvent>>,
) {
    let video_id = req.video_id.trim().to_owned();
    let track_key = req.track_key.clone();
    let playback_position_sec = req.playback_position_sec;

    let capture_buffer = Arc::new(CaptureBuffer {
        raw: Mutex::new(Vec::new()),
        started_at,
        started_wall_unix_ms,
        first_packet_delay_ms: Mutex::new(None),
        first_audible_delay_ms: Mutex::new(None),
        last_packet_delay_ms: Mutex::new(0),
    });
    captures().lock().insert(job_id as i64, Arc::clone(&capture_buffer));

    // Capture the endpoint that actually carries the media app's audio, not only
    // the default endpoint: per-app routing can send music to another device.
    let capture_device_id: Option<Vec<u16>> = {
        let source_app_id = req.source_app_id.clone();
        spawn_blocking(move || {
            crate::sys::m07::mixer_sessions::resolve_render_device_id_for_source(&source_app_id)
        })
        .await
        .ok()
        .flatten()
        .map(|device_id| device_id.encode_utf16().collect())
    };

    let start_result = start_loopback(
        capture_device_id.as_deref(),
        None,
        LegacyCallbacks {
            on_data: Some(capture_on_data),
            context: job_id as i64,
            ..LegacyCallbacks::default()
        },
    );
    let (handle, format, _hresult) = match start_result {
        Ok(started) => started,
        Err((err, _hr)) => {
            captures().lock().remove(&(job_id as i64));
            emit_failure(
                &queue,
                job_id,
                &video_id,
                &track_key,
                playback_position_sec,
                format!("loopback start failed: {err}"),
            );
            return;
        }
    };

    let fetch_req = req.clone();
    let mut fetch_task = tokio::spawn(async move { fetch_reference_features(&fetch_req).await });
    let mut fetched: Option<Result<(String, Arc<BandFeatures>), String>> = None;
    let mut elapsed_secs = 0u64;

    // Stop early only with a strong match; otherwise keep capturing to 30 s.
    for checkpoint in EARLY_CHECK_SECONDS {
        tokio::time::sleep(Duration::from_secs(checkpoint - elapsed_secs)).await;
        elapsed_secs = checkpoint;
        if fetched.is_none() && fetch_task.is_finished() {
            fetched = Some(match (&mut fetch_task).await {
                Ok(result) => result,
                Err(_) => Err("reference fetch task failed".to_owned()),
            });
        }
        match &fetched {
            Some(Err(reason)) => {
                stop_loopback(handle);
                captures().lock().remove(&(job_id as i64));
                emit_failure(
                    &queue,
                    job_id,
                    &video_id,
                    &track_key,
                    playback_position_sec,
                    reason.clone(),
                );
                return;
            }
            Some(Ok((studio_video_id, reference))) => {
                let (
                    raw,
                    capture_delay_ms,
                    first_audible_delay_ms,
                    captured_duration_sec,
                    captured_end_unix_ms,
                ) = snapshot_capture(&capture_buffer, &format);
                let reference_for_check = Arc::clone(reference);
                let check_format = format;
                let check = spawn_blocking(move || {
                    align_capture(&raw, &check_format, &reference_for_check)
                })
                .await;
                if let Ok(Ok(hit)) = check
                    && hit.confidence >= EARLY_MIN_CONFIDENCE
                {
                    stop_loopback(handle);
                    captures().lock().remove(&(job_id as i64));
                    emit_success(
                        &queue,
                        job_id,
                        &video_id,
                        &track_key,
                        playback_position_sec,
                        req.playback_rate,
                        capture_delay_ms,
                        first_audible_delay_ms,
                        captured_duration_sec,
                        captured_end_unix_ms,
                        studio_video_id,
                        reference.duration_secs(),
                        hit,
                    );
                    return;
                }
            }
            None => {}
        }
    }

    tokio::time::sleep(Duration::from_secs(
        CAPTURE_SECONDS.saturating_sub(elapsed_secs),
    ))
    .await;
    stop_loopback(handle);
    let taken = captures().lock().remove(&(job_id as i64));
    let (raw, capture_delay_ms, first_audible_delay_ms, captured_duration_sec, captured_end_unix_ms) =
        taken.map_or_else(
            || (Vec::new(), 0, 0, 0.0, 0),
            |buf| snapshot_capture(&buf, &format),
        );

    let (studio_video_id, reference) = match fetched {
        Some(Ok(result)) => result,
        Some(Err(reason)) => {
            emit_failure(
                &queue,
                job_id,
                &video_id,
                &track_key,
                playback_position_sec,
                reason,
            );
            return;
        }
        None => match tokio::time::timeout(Duration::from_secs(10), fetch_task).await {
            Ok(Ok(Ok(result))) => result,
            Ok(Ok(Err(reason))) => {
                emit_failure(
                    &queue,
                    job_id,
                    &video_id,
                    &track_key,
                    playback_position_sec,
                    reason,
                );
                return;
            }
            Ok(Err(_)) | Err(_) => {
                emit_failure(
                    &queue,
                    job_id,
                    &video_id,
                    &track_key,
                    playback_position_sec,
                    "reference fetch task failed".to_owned(),
                );
                return;
            }
        },
    };

    let capture_format = format;
    let reference_for_final = Arc::clone(&reference);
    let alignment =
        spawn_blocking(move || align_capture(&raw, &capture_format, &reference_for_final)).await;

    let hit = match alignment {
        Ok(Ok(hit)) => hit,
        Ok(Err(reason)) => {
            emit_failure(
                &queue,
                job_id,
                &video_id,
                &track_key,
                playback_position_sec,
                reason,
            );
            return;
        }
        Err(_) => {
            emit_failure(
                &queue,
                job_id,
                &video_id,
                &track_key,
                playback_position_sec,
                "alignment task failed".to_owned(),
            );
            return;
        }
    };

    emit_success(
        &queue,
        job_id,
        &video_id,
        &track_key,
        playback_position_sec,
        req.playback_rate,
        capture_delay_ms,
        first_audible_delay_ms,
        captured_duration_sec,
        captured_end_unix_ms,
        &studio_video_id,
        reference.duration_secs(),
        hit,
    );
}

fn align_capture(
    raw: &[u8],
    format: &LoopbackFormat,
    reference: &BandFeatures,
) -> Result<AlignmentMatch, String> {
    let mono = raw_pcm_to_mono(raw, format);
    if mono.len() < 8_000 {
        return Err("captured audio too short".to_owned());
    }
    let captured_features =
        extract_band_features(&mono, u32::try_from(format.sample_rate).unwrap_or(0));
    align_audio_features(&captured_features, reference)
        .ok_or_else(|| "no confident audio match".to_owned())
}

fn snapshot_capture(
    buffer: &CaptureBuffer,
    format: &LoopbackFormat,
) -> (Vec<u8>, u64, u64, f64, u64) {
    let raw = buffer.raw.lock().clone();
    let delay = buffer.first_packet_delay_ms.lock().unwrap_or(0);
    let audible = buffer.first_audible_delay_ms.lock().unwrap_or(0);
    let duration_sec = capture_audio_duration_secs(raw.len(), format);
    let last_packet_ms = *buffer.last_packet_delay_ms.lock();
    let end_unix_ms = buffer.started_wall_unix_ms.saturating_add(last_packet_ms);
    (raw, delay, audible, duration_sec, end_unix_ms)
}

fn capture_audio_duration_secs(len_bytes: usize, format: &LoopbackFormat) -> f64 {
    let sample_rate = usize::try_from(format.sample_rate.max(0)).unwrap_or(0);
    let channels = usize::try_from(format.channels.max(1)).unwrap_or(1);
    let bytes_per_sample = usize::try_from(format.bits_per_sample / 8).unwrap_or(0);
    let frame_bytes = channels.saturating_mul(bytes_per_sample);
    if sample_rate == 0 || frame_bytes == 0 {
        return 0.0;
    }
    (len_bytes / frame_bytes) as f64 / sample_rate as f64
}

#[allow(clippy::too_many_arguments)]
fn emit_success(
    queue: &EventQueue<MediaEvent>,
    job_id: u64,
    video_id: &str,
    track_key: &str,
    playback_position_sec: f64,
    playback_rate: f64,
    capture_delay_ms: u64,
    first_audible_delay_ms: u64,
    captured_duration_sec: f64,
    captured_end_unix_ms: u64,
    studio_video_id: &str,
    reference_duration_secs: f64,
    hit: AlignmentMatch,
) {
    let (effective_pos, intercept) = compute_effective_intercept(
        playback_position_sec,
        playback_rate,
        capture_delay_ms,
        hit.speed,
        hit.shift_sec,
    );
    let _ = queue.push(MediaEvent::AudioAlignCompleted {
        job_id,
        video_id: video_id.to_owned(),
        track_key: track_key.to_owned(),
        ok: true,
        speed: hit.speed,
        intercept,
        shift_sec: hit.shift_sec,
        confidence: hit.confidence,
        playback_position_sec: effective_pos,
        studio_video_id: studio_video_id.to_owned(),
        reference_duration_secs,
        capture_delay_ms,
        first_audible_delay_ms,
        captured_duration_sec,
        captured_end_unix_ms,
        reason: String::new(),
    });
}

fn emit_failure(
    queue: &EventQueue<MediaEvent>,
    job_id: u64,
    video_id: &str,
    track_key: &str,
    playback_position_sec: f64,
    reason: String,
) {
    let _ = queue.push(MediaEvent::AudioAlignCompleted {
        job_id,
        video_id: video_id.to_owned(),
        track_key: track_key.to_owned(),
        ok: false,
        speed: 1.0,
        intercept: 0.0,
        shift_sec: 0.0,
        confidence: 0.0,
        playback_position_sec,
        studio_video_id: String::new(),
        reference_duration_secs: 0.0,
        capture_delay_ms: 0,
        first_audible_delay_ms: 0,
        captured_duration_sec: 0.0,
        captured_end_unix_ms: 0,
        reason,
    });
}

fn raw_pcm_to_mono(raw: &[u8], format: &LoopbackFormat) -> Vec<f32> {
    let channels = usize::try_from(format.channels.max(1)).unwrap_or(1);
    let bytes_per_sample = usize::try_from(format.bits_per_sample / 8).unwrap_or(0);
    if bytes_per_sample == 0 {
        return Vec::new();
    }
    let frame_bytes = channels.saturating_mul(bytes_per_sample);
    if frame_bytes == 0 || raw.len() < frame_bytes {
        return Vec::new();
    }
    let mut out = Vec::with_capacity(raw.len() / frame_bytes);
    for frame in raw.chunks_exact(frame_bytes) {
        let mut sum = 0.0_f32;
        for channel in 0..channels {
            let offset = channel * bytes_per_sample;
            if let Ok(sample) = decode_sample(
                &frame[offset..offset + bytes_per_sample],
                0,
                format.is_float,
                format.bits_per_sample,
            ) {
                sum += sample;
            }
        }
        out.push(sum / channels as f32);
    }
    out
}

fn pcm_i16_to_mono(pcm: &[i16], channels: u32) -> Vec<f32> {
    let channels = usize::try_from(channels.max(1)).unwrap_or(1);
    if channels == 1 {
        return pcm.iter().map(|&s| f32::from(s) / 32768.0).collect();
    }
    let mut out = Vec::with_capacity(pcm.len() / channels);
    for frame in pcm.chunks_exact(channels) {
        let sum: f32 = frame.iter().map(|&s| f32::from(s)).sum();
        out.push(sum / (channels as f32 * 32768.0));
    }
    out
}

async fn fetch_reference_features(
    req: &AudioAlignRequest,
) -> Result<(String, Arc<BandFeatures>), String> {
    let title = req.title.trim();
    let artist = req.artist.trim();
    if title.is_empty() {
        return Err("missing reference track title".to_owned());
    }
    let cache_key = format!("{title}|{artist}|{}", req.duration_seconds.max(0));
    if let Some(hit) = reference_cache().lock().get(&cache_key).cloned() {
        return Ok(hit);
    }

    let client = http_client().map_err(|e| format!("http client failed: {e}"))?;
    let (studio_id, visitor_data) =
        search_studio_video_id(client, title, artist, req.duration_seconds).await?;
    let source = fetch_audio_source(client, &studio_id, &visitor_data).await?;
    let download_client = audio_download_client()?;
    let bytes = download_audio(download_client, &source).await?;
    let extension = match source {
        AudioSource::Hls(_) => "aac",
        AudioSource::Direct(_) => "m4a",
    };

    let temp_path = std::env::temp_dir().join(format!(
        "vnotch-audio-align-{}-{}.{extension}",
        std::process::id(),
        next_job_id()
    ));
    std::fs::write(&temp_path, &bytes).map_err(|e| format!("temp audio write failed: {e}"))?;
    let decode_path = temp_path.clone();
    let decoded = spawn_blocking(move || {
        use std::os::windows::ffi::OsStrExt;
        let wide: Vec<u16> = decode_path.as_os_str().encode_wide().collect();
        decode_media_foundation_pcm_raw(&wide, MAX_DECODED_PCM_BYTES)
    })
    .await;
    let _ = std::fs::remove_file(&temp_path);

    let (pcm, channels, sample_rate) = decoded
        .map_err(|_| "reference decode task failed".to_owned())?
        .map_err(|hr| format!("reference audio decode failed: 0x{hr:08X}"))?;
    if pcm.is_empty() || channels == 0 || sample_rate == 0 {
        return Err("reference audio decode returned no PCM data".to_owned());
    }
    let mono = pcm_i16_to_mono(&pcm, channels);
    let features = spawn_blocking(move || extract_band_features(&mono, sample_rate))
        .await
        .map_err(|_| "reference feature task failed".to_owned())?;
    if features.frames.len() < 100 {
        return Err("reference audio too short".to_owned());
    }
    let shared = Arc::new(features);
    let entry = (studio_id, Arc::clone(&shared));
    let mut cache = reference_cache().lock();
    if cache.len() >= MAX_REFERENCE_CACHE {
        cache.clear();
    }
    cache.insert(cache_key, entry.clone());
    Ok(entry)
}

/// Strips a featured-artist credit from the song title for studio-reference
/// search and matching. Music-video titles often put the guest in the title
/// ("Bring Me To Life  ft. Paul McCoy"), while the studio track is just
/// "Bring Me To Life".
fn strip_featured_from_title(title: &str) -> String {
    let collapsed = title.split_whitespace().collect::<Vec<_>>().join(" ");
    let lower = collapsed.to_ascii_lowercase();
    for marker in [" ft. ", " feat. ", " featuring "] {
        if let Some(pos) = lower.find(marker) {
            let head = collapsed[..pos].trim();
            if !head.is_empty() {
                return head.to_owned();
            }
        }
    }
    collapsed
}

async fn search_studio_video_id(
    client: &reqwest::Client,
    title: &str,
    artist: &str,
    duration_seconds: i64,
) -> Result<(String, String), String> {
    let studio_title = strip_featured_from_title(title);
    let studio_artist = artist.split_whitespace().collect::<Vec<_>>().join(" ");
    let query = if studio_artist.is_empty() {
        studio_title.clone()
    } else {
        format!("{studio_title} {studio_artist}")
    };
    let body = serde_json::json!({
        "query": query,
        "params": YTM_SEARCH_PARAMS,
        "context": {
            "client": {
                "clientName": "WEB_REMIX",
                "clientVersion": YTM_CLIENT_VERSION,
                "hl": "en",
                "gl": "US"
            }
        }
    });
    let resp = client
        .post("https://music.youtube.com/youtubei/v1/search")
        .header("Origin", "https://music.youtube.com")
        .header("Referer", "https://music.youtube.com/")
        .timeout(Duration::from_secs(8))
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("YouTube Music search failed: {e}"))?;
    if !resp.status().is_success() {
        return Err(format!(
            "YouTube Music search status {}",
            resp.status().as_u16()
        ));
    }
    let bytes = read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES)
        .await
        .ok_or_else(|| "YouTube Music search response too large".to_owned())?;
    // A fan-made edit can be much longer than the studio track. First try the
    // exact duration, then accept the best title/artist match without a
    // duration gate so the studio reference is still found.
    let meta = LyricsLookupMeta {
        title: &studio_title,
        artist: &studio_artist,
        duration_secs: duration_seconds,
    };
    let video_id = extract_ytm_search_video_id(&bytes, meta)
        .or_else(|| {
            extract_ytm_search_video_id(
                &bytes,
                LyricsLookupMeta {
                    duration_secs: 0,
                    ..meta
                },
            )
        })
        .ok_or_else(|| "no matching studio track found".to_owned())?;
    let visitor_data = serde_json::from_slice::<Value>(&bytes)
        .ok()
        .and_then(|root| {
            root.pointer("/responseContext/visitorData")
                .and_then(Value::as_str)
                .map(str::to_owned)
        })
        .unwrap_or_default();
    Ok((video_id, visitor_data))
}

fn audio_download_client() -> Result<&'static reqwest::Client, String> {
    if let Some(client) = AUDIO_DOWNLOAD_CLIENT.get() {
        return Ok(client);
    }
    let client = reqwest::Client::builder()
        .user_agent(VISIONOS_UA)
        .http1_only()
        .redirect(reqwest::redirect::Policy::none())
        .connect_timeout(Duration::from_millis(1500))
        .timeout(Duration::from_secs(30))
        .build()
        .map_err(|e| format!("audio download client failed: {e}"))?;
    Ok(AUDIO_DOWNLOAD_CLIENT.get_or_init(|| client))
}

async fn download_audio_chunks(client: &reqwest::Client, url: &str) -> Result<Vec<u8>, String> {
    const CHUNK_BYTES: usize = 1024 * 1024;
    let mut out = Vec::new();
    let mut known_total: Option<u64> = None;
    loop {
        let start = out.len();
        if let Some(total) = known_total
            && start as u64 >= total
        {
            break;
        }
        let mut end = start + CHUNK_BYTES - 1;
        if let Some(total) = known_total {
            let last = usize::try_from(total.saturating_sub(1)).unwrap_or(end);
            end = end.min(last);
        }
        let resp = client
            .get(url)
            .header("Range", format!("bytes={start}-{end}"))
            .timeout(Duration::from_secs(25))
            .send()
            .await
            .map_err(|e| format!("audio download failed: {e}"))?;
        if !resp.status().is_success() {
            return Err(format!("audio download status {}", resp.status().as_u16()));
        }
        let total = resp
            .headers()
            .get("content-range")
            .and_then(|value| value.to_str().ok())
            .and_then(parse_content_range_total);
        if known_total.is_none() {
            known_total = total;
        }
        let chunk = read_limited_bytes(resp, MAX_AUDIO_DOWNLOAD_BYTES)
            .await
            .ok_or_else(|| "audio download failed or too large".to_owned())?;
        if chunk.is_empty() {
            break;
        }
        if out.len().saturating_add(chunk.len()) > MAX_AUDIO_DOWNLOAD_BYTES {
            return Err("audio download too large".to_owned());
        }
        out.extend_from_slice(&chunk);
        if let Some(total) = known_total {
            if out.len() as u64 >= total {
                break;
            }
        } else if chunk.len() < CHUNK_BYTES {
            break;
        }
    }
    if out.is_empty() {
        return Err("audio download empty".to_owned());
    }
    Ok(out)
}

fn parse_content_range_total(value: &str) -> Option<u64> {
    value.rsplit('/').next()?.trim().parse::<u64>().ok()
}

enum AudioSource {
    Hls(String),
    Direct(String),
}

async fn fetch_audio_source(
    client: &reqwest::Client,
    video_id: &str,
    visitor_data: &str,
) -> Result<AudioSource, String> {
    let body = serde_json::json!({
        "videoId": video_id,
        "contentCheckOk": true,
        "racyCheckOk": true,
        "context": {
            "client": {
                "clientName": "VISIONOS",
                "clientVersion": VISIONOS_CLIENT_VERSION,
                "deviceMake": "Apple",
                "deviceModel": "RealityDevice17,1",
                "userAgent": VISIONOS_UA,
                "osName": "visionOS",
                "osVersion": "26.5.23O471",
                "hl": "en",
                "gl": "US",
                "visitorData": visitor_data
            }
        }
    });
    let resp = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("User-Agent", VISIONOS_UA)
        .header("X-YouTube-Client-Name", VISIONOS_CLIENT_NAME)
        .header("X-YouTube-Client-Version", VISIONOS_CLIENT_VERSION)
        .header("X-Goog-Visitor-Id", visitor_data)
        .header("Origin", "https://www.youtube.com")
        .timeout(Duration::from_secs(8))
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("YouTube player request failed: {e}"))?;
    if !resp.status().is_success() {
        return Err(format!(
            "YouTube player status {}",
            resp.status().as_u16()
        ));
    }
    let bytes = read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES * 2)
        .await
        .ok_or_else(|| "YouTube player response too large".to_owned())?;
    parse_audio_source(&bytes).ok_or_else(|| "no playable audio stream".to_owned())
}

fn parse_audio_source(bytes: &[u8]) -> Option<AudioSource> {
    let root: Value = serde_json::from_slice(bytes).ok()?;
    let status = root
        .pointer("/playabilityStatus/status")
        .and_then(Value::as_str)
        .unwrap_or_default();
    if status != "OK" {
        return None;
    }
    if let Some(hls) = root
        .pointer("/streamingData/hlsManifestUrl")
        .and_then(Value::as_str)
        && is_allowed_audio_url(hls)
    {
        return Some(AudioSource::Hls(hls.to_owned()));
    }
    pick_direct_audio_url(&root).map(AudioSource::Direct)
}

#[cfg(test)]
fn parse_audio_stream_url(bytes: &[u8]) -> Option<String> {
    let root: Value = serde_json::from_slice(bytes).ok()?;
    let status = root
        .pointer("/playabilityStatus/status")
        .and_then(Value::as_str)
        .unwrap_or_default();
    if status != "OK" {
        return None;
    }
    pick_direct_audio_url(&root)
}

fn pick_direct_audio_url(root: &Value) -> Option<String> {
    let formats = root
        .pointer("/streamingData/adaptiveFormats")
        .and_then(Value::as_array)?;
    let mut best: Option<(u8, u64, String)> = None;
    for format in formats {
        let mime = format
            .get("mimeType")
            .and_then(Value::as_str)
            .unwrap_or_default();
        if !mime.starts_with("audio/") {
            continue;
        }
        let Some(url) = format.get("url").and_then(Value::as_str) else {
            continue;
        };
        if !is_allowed_audio_url(url) {
            continue;
        }
        let itag = format.get("itag").and_then(Value::as_u64).unwrap_or(0);
        let rank = match itag {
            140 => 4,
            139 => 3,
            251 => 2,
            _ if mime.starts_with("audio/mp4") => 1,
            _ => 0,
        };
        let bitrate = format.get("bitrate").and_then(Value::as_u64).unwrap_or(0);
        let better = best
            .as_ref()
            .is_none_or(|(best_rank, best_bitrate, _)| {
                rank > *best_rank || (rank == *best_rank && bitrate > *best_bitrate)
            });
        if better {
            best = Some((rank, bitrate, url.to_owned()));
        }
    }
    best.map(|(_, _, url)| url)
}

async fn download_audio(
    client: &reqwest::Client,
    source: &AudioSource,
) -> Result<Vec<u8>, String> {
    match source {
        AudioSource::Hls(url) => download_hls_adts(client, url).await,
        AudioSource::Direct(url) => download_audio_chunks(client, url).await,
    }
}

async fn fetch_limited_text(
    client: &reqwest::Client,
    url: &str,
    max_bytes: usize,
) -> Result<String, String> {
    let resp = client
        .get(url)
        .timeout(Duration::from_secs(15))
        .send()
        .await
        .map_err(|e| format!("audio playlist download failed: {e}"))?;
    if !resp.status().is_success() {
        return Err(format!(
            "audio playlist status {}",
            resp.status().as_u16()
        ));
    }
    let bytes = read_limited_bytes(resp, max_bytes)
        .await
        .ok_or_else(|| "audio playlist missing or too large".to_owned())?;
    String::from_utf8(bytes).map_err(|_| "audio playlist is not UTF-8".to_owned())
}

async fn download_hls_adts(
    client: &reqwest::Client,
    manifest_url: &str,
) -> Result<Vec<u8>, String> {
    const PLAYLIST_MAX_BYTES: usize = 1024 * 1024;
    const SEGMENT_MAX_BYTES: usize = 2 * 1024 * 1024;
    let master = fetch_limited_text(client, manifest_url, PLAYLIST_MAX_BYTES).await?;
    let media_url = select_audio_playlist_url(&master, manifest_url)
        .ok_or_else(|| "no AAC audio playlist in HLS manifest".to_owned())?;
    let playlist = if media_url == manifest_url {
        master
    } else {
        fetch_limited_text(client, &media_url, PLAYLIST_MAX_BYTES).await?
    };
    let segments = playlist_segment_urls(&playlist, &media_url);
    if segments.is_empty() {
        return Err("HLS audio playlist has no segments".to_owned());
    }
    let mut out = Vec::new();
    for segment_url in segments {
        let resp = client
            .get(&segment_url)
            .timeout(Duration::from_secs(15))
            .send()
            .await
            .map_err(|e| format!("audio segment download failed: {e}"))?;
        if !resp.status().is_success() {
            return Err(format!("audio segment status {}", resp.status().as_u16()));
        }
        let bytes = read_limited_bytes(resp, SEGMENT_MAX_BYTES)
            .await
            .ok_or_else(|| "audio segment missing or too large".to_owned())?;
        let payload = strip_id3_tags(&bytes);
        if payload.is_empty() {
            continue;
        }
        if !is_adts_frame_start(payload) {
            return Err("HLS audio segment is not ADTS AAC".to_owned());
        }
        if out.len().saturating_add(payload.len()) > MAX_AUDIO_DOWNLOAD_BYTES {
            return Err("audio download too large".to_owned());
        }
        out.extend_from_slice(payload);
    }
    if out.is_empty() {
        return Err("HLS audio download empty".to_owned());
    }
    Ok(out)
}

fn select_audio_playlist_url(master: &str, master_url: &str) -> Option<String> {
    let mut preferred = None;
    let mut fallback = None;
    for line in master.lines() {
        let line = line.trim();
        if !line.starts_with("#EXT-X-MEDIA:") || !line.contains("TYPE=AUDIO") {
            continue;
        }
        let Some(uri) = extract_quoted_attr(line, "URI") else {
            continue;
        };
        let resolved = resolve_url(master_url, uri);
        if !is_allowed_audio_url(&resolved) {
            continue;
        }
        if uri.contains("/itag/234/") || uri.contains("itag=234") {
            preferred = Some(resolved);
            break;
        }
        if fallback.is_none() {
            fallback = Some(resolved);
        }
    }
    if preferred.is_some() || fallback.is_some() {
        return preferred.or(fallback);
    }
    if master
        .lines()
        .any(|line| line.trim_start().starts_with("#EXTINF"))
    {
        return Some(master_url.to_owned());
    }
    None
}

fn extract_quoted_attr<'a>(line: &'a str, key: &str) -> Option<&'a str> {
    let needle = format!("{key}=\"");
    let start = line.find(&needle)? + needle.len();
    let rest = &line[start..];
    let end = rest.find('"')?;
    Some(&rest[..end])
}

fn resolve_url(base: &str, relative: &str) -> String {
    reqwest::Url::parse(base)
        .ok()
        .and_then(|url| url.join(relative).ok())
        .map_or_else(|| relative.to_owned(), |url| url.to_string())
}

fn playlist_segment_urls(playlist: &str, media_url: &str) -> Vec<String> {
    let mut out = Vec::new();
    for line in playlist.lines() {
        let line = line.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let resolved = resolve_url(media_url, line);
        if is_allowed_audio_url(&resolved) {
            out.push(resolved);
        }
    }
    out
}

fn strip_id3_tags(mut data: &[u8]) -> &[u8] {
    loop {
        if data.len() >= 10 && &data[..3] == b"ID3" {
            let flags = data[5];
            let size = ((usize::from(data[6] & 0x7F)) << 21)
                | ((usize::from(data[7] & 0x7F)) << 14)
                | ((usize::from(data[8] & 0x7F)) << 7)
                | usize::from(data[9] & 0x7F);
            let mut total = 10 + size;
            if flags & 0x10 != 0 {
                total += 10;
            }
            if total <= data.len() {
                data = &data[total..];
                continue;
            }
            return &data[data.len()..];
        }
        return data;
    }
}

fn is_adts_frame_start(data: &[u8]) -> bool {
    data.len() >= 2 && data[0] == 0xFF && (data[1] & 0xF0) == 0xF0
}

fn is_allowed_audio_url(url: &str) -> bool {
    let Ok(parsed) = reqwest::Url::parse(url) else {
        return false;
    };
    if parsed.scheme() != "https" {
        return false;
    }
    parsed.host_str().is_some_and(|host| {
        host.eq_ignore_ascii_case("googlevideo.com")
            || host
                .to_ascii_lowercase()
                .ends_with(".googlevideo.com")
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_best_mp4_audio_stream() {
        let payload = serde_json::json!({
            "playabilityStatus": { "status": "OK" },
            "streamingData": {
                "adaptiveFormats": [
                    {
                        "mimeType": "audio/webm; codecs=\"opus\"",
                        "bitrate": 160000,
                        "url": "https://rr1---sn-test.googlevideo.com/videoplayback?id=webm"
                    },
                    {
                        "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"",
                        "bitrate": 129000,
                        "url": "https://rr1---sn-test.googlevideo.com/videoplayback?id=mp4a"
                    },
                    {
                        "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"",
                        "bitrate": 48000,
                        "url": "https://rr1---sn-test.googlevideo.com/videoplayback?id=low"
                    },
                    {
                        "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"",
                        "bitrate": 130000,
                        "url": "https://evil.example.com/audio"
                    }
                ]
            }
        });
        let bytes = serde_json::to_vec(&payload).unwrap_or_default();
        assert_eq!(
            parse_audio_stream_url(&bytes).as_deref(),
            Some("https://rr1---sn-test.googlevideo.com/videoplayback?id=mp4a")
        );
    }

    #[test]
    fn rejects_non_ok_player_status() {
        let payload = serde_json::json!({
            "playabilityStatus": { "status": "LOGIN_REQUIRED" },
            "streamingData": { "adaptiveFormats": [] }
        });
        let bytes = serde_json::to_vec(&payload).unwrap_or_default();
        assert_eq!(parse_audio_stream_url(&bytes), None);
    }

    #[test]
    fn selects_aac_hls_playlist_and_strips_id3() {
        let master = "#EXTM3U\n\
            #EXT-X-MEDIA:URI=\"https://manifest.googlevideo.com/api/manifest/hls_playlist/itag/233/x.m3u8\",TYPE=AUDIO,GROUP-ID=\"233\"\n\
            #EXT-X-MEDIA:URI=\"https://manifest.googlevideo.com/api/manifest/hls_playlist/itag/234/x.m3u8\",TYPE=AUDIO,GROUP-ID=\"234\"\n";
        assert_eq!(
            select_audio_playlist_url(master, "https://manifest.googlevideo.com/master.m3u8")
                .as_deref(),
            Some("https://manifest.googlevideo.com/api/manifest/hls_playlist/itag/234/x.m3u8")
        );
        let mut tag = vec![b'I', b'D', b'3', 4, 0, 0, 0, 0, 0, 5];
        tag.extend_from_slice(b"title");
        tag.extend_from_slice(&[0xFF, 0xF1, 0x50, 0x80]);
        let payload = strip_id3_tags(&tag);
        assert!(is_adts_frame_start(payload));
        assert_eq!(payload, &[0xFF, 0xF1, 0x50, 0x80]);
    }

    #[test]
    fn resolves_hls_segment_urls() {
        let playlist = "#EXTM3U\n#EXTINF:7.0,\nhttps://rr1---sn.googlevideo.com/videoplayback/id/1\n";
        let urls = playlist_segment_urls(playlist, "https://manifest.googlevideo.com/p.m3u8");
        assert_eq!(
            urls.as_slice(),
            ["https://rr1---sn.googlevideo.com/videoplayback/id/1"]
        );
    }

    #[test]
    #[ignore = "live network and Media Foundation decode"]
    fn live_fetch_reference_decodes_and_self_aligns() {
        let req = AudioAlignRequest {
            video_id: "test".to_owned(),
            track_key: String::new(),
            title: "If U Think I'm Pretty".to_owned(),
            artist: "Artemas".to_owned(),
            duration_seconds: 129,
            playback_position_sec: 0.0,
            source_app_id: String::new(),
            playback_rate: 1.0,
        };
        let (_studio_id, features) = runtime()
            .expect("runtime")
            .block_on(fetch_reference_features(&req))
            .expect("reference fetch and decode");
        assert!(features.frames.len() > 1000, "frames {}", features.frames.len());
        let hit = align_audio_features(&features, &features).expect("self alignment");
        assert!((hit.speed - 1.0).abs() < 0.002, "speed {}", hit.speed);
        assert!(hit.shift_sec.abs() < 0.05, "shift {}", hit.shift_sec);
        eprintln!(
            "LIVE-REF frames={} duration={:.1}s conf={:.2}",
            features.frames.len(),
            features.duration_secs(),
            hit.confidence
        );
    }

    #[test]
    #[ignore = "live network and Media Foundation decode"]
    fn live_fetch_flashing_lights_fan_duration_finds_studio_reference() {
        // The fan-made Alternate Intro video is 341 s, much longer than the
        // studio track. Searching with the video duration must fall back to the
        // shorter studio reference instead of failing.
        let req = AudioAlignRequest {
            video_id: "fan-edit".to_owned(),
            track_key: String::new(),
            title: "Flashing Lights".to_owned(),
            artist: "Kanye West".to_owned(),
            duration_seconds: 341,
            playback_position_sec: 0.0,
            source_app_id: String::new(),
            playback_rate: 1.0,
        };
        let (studio_id, features) = runtime()
            .expect("runtime")
            .block_on(fetch_reference_features(&req))
            .expect("studio reference fetch and decode");
        eprintln!(
            "LIVE-REF fan base id={} duration={:.1}s frames={}",
            studio_id,
            features.duration_secs(),
            features.frames.len()
        );
        assert!(
            features.duration_secs() > 200.0 && features.duration_secs() < 280.0,
            "expected ~237 s studio track, got {:.1}s",
            features.duration_secs()
        );
    }

    #[test]
    fn computes_effective_pos_and_intercept_with_capture_delay() {
        let (effective_pos, intercept) = compute_effective_intercept(10.0, 1.0, 250, 1.005, 12.3);
        assert!((effective_pos - 10.25).abs() < 1e-6);
        assert!((intercept - (12.3 - 1.005 * 10.25)).abs() < 1e-6);

        let (effective_fast, _) = compute_effective_intercept(10.0, 1.5, 200, 1.0, 10.3);
        assert!((effective_fast - 10.3).abs() < 1e-6);
    }

    #[test]
    fn strips_featured_artist_from_studio_search_title() {
        assert_eq!(
            strip_featured_from_title("Bring Me To Life  ft. Paul McCoy"),
            "Bring Me To Life"
        );
        assert_eq!(
            strip_featured_from_title("Song feat. Guest Artist"),
            "Song"
        );
        assert_eq!(
            strip_featured_from_title("Song featuring Guest"),
            "Song"
        );
        assert_eq!(strip_featured_from_title("Plain  Song"), "Plain Song");
    }

    #[test]
    fn converts_stereo_pcm_to_mono() {
        let mono = pcm_i16_to_mono(&[32767, -32768, 16384, 16384], 2);
        assert_eq!(mono.len(), 2);
        assert!(mono[0].abs() < 0.001);
        assert!((mono[1] - 0.5).abs() < 0.001);
    }

    #[test]
    fn capture_duration_uses_pcm_length() {
        let format = LoopbackFormat {
            sample_rate: 48_000,
            channels: 2,
            bits_per_sample: 16,
            is_float: false,
        };
        // One second of stereo 16-bit PCM: 48000 frames * 4 bytes.
        let duration = capture_audio_duration_secs(48_000 * 4, &format);
        assert!((duration - 1.0).abs() < 1e-9, "duration {duration}");
        assert_eq!(capture_audio_duration_secs(0, &format), 0.0);
    }

    #[test]
    fn converts_16_bit_stereo_loopback_packets() {
        let format = LoopbackFormat {
            sample_rate: 48_000,
            channels: 2,
            bits_per_sample: 16,
            is_float: false,
        };
        let mut raw = Vec::new();
        for (l, r) in [(16384_i16, 16384_i16), (-16384, -16384)] {
            raw.extend_from_slice(&l.to_le_bytes());
            raw.extend_from_slice(&r.to_le_bytes());
        }
        let mono = raw_pcm_to_mono(&raw, &format);
        assert_eq!(mono.len(), 2);
        assert!((mono[0] - 0.5).abs() < 0.001);
        assert!((mono[1] + 0.5).abs() < 0.001);
    }
}
