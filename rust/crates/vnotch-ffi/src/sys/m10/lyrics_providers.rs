//! Multi-provider parallel async lyrics and `YouTube` subtitle coordinator (`LyricsService`).

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use parking_lot::Mutex;
use reqwest::Client;
use serde::{Deserialize, Serialize};
use vnotch_core::VnCoreError;
use vnotch_core::foundation::catalog_match::spotify_extract_track_id;
use vnotch_core::lyrics::{
    BoundedLruCache, LyricFormatKind, LyricsMatchConfidence, LyricsProvider, LyricsRaceArbiter,
    LyricsSyncTier,
    ParsedLyricLine, ParsedLyrics, candidate_match_confidence, classify_sync_tier,
    normalize_provider_order, parse_lyrics, parse_provider_order,
};
use vnotch_core::media::youtube::{
    YoutubeParseKind, YoutubeSubtitleTrack, is_allowed_caption_base_url, order_subtitle_tracks,
    parse_youtube_payload,
};

use super::http_shared::{
    MAX_TEXT_RESPONSE_BYTES, MediaEvent, http_client, next_job_id, read_limited_bytes,
    resolve_media_queue, runtime,
};
use super::lyrics_upstreams::{
    ProviderHit, ProviderOutcome, SharedLookupContext, fetch_musixmatch_token,
    try_fetch_from_provider,
};
use crate::events::EventQueue;

const PROVIDER_COOLDOWN_BASE_SECS: u64 = 120;
const PROVIDER_COOLDOWN_MAX_SECS: u64 = 1800;
const PROVIDER_COOLDOWN_MAX_SHIFT: u32 = 4;
const TIMEOUT_YT_SUBTITLES: Duration = Duration::from_millis(2500);
const WAVE_1_CONCURRENCY: usize = 10;
const WAVE_2_DELAY: Duration = Duration::from_millis(120);
const WORD_TIEBREAK_GRACE: Duration = Duration::from_millis(60);
const FIT_TIEBREAK_GRACE: Duration = Duration::from_millis(900);
const DISK_CACHE_VERSION: u32 = 2;
const DISK_CACHE_MAX_ENTRIES: usize = 300;
const DISK_CACHE_MAX_BYTES: u64 = 25 * 1024 * 1024;
const DISK_CACHE_MAX_ENTRY_BYTES: u64 = 2 * 1024 * 1024;

const fn default_true() -> bool {
    true
}

/// Request JSON accepted by `vn_lyrics_fetch_async`.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LyricsFetchRequestJson {
    /// Track title.
    pub title: String,
    /// Artist string.
    #[serde(default)]
    pub artist: String,
    /// Album title.
    #[serde(default)]
    pub album: String,
    /// Duration in seconds.
    #[serde(default)]
    pub duration_seconds: i64,
    /// Optional provider preference list string.
    #[serde(default)]
    pub provider_order: String,
    /// Optional Spotify track ID or URI.
    #[serde(default)]
    pub spotify_track_id: String,
    /// Optional `YouTube` video ID when known from browser/media metadata.
    #[serde(default)]
    pub youtube_video_id: String,
    /// Prioritize syllable timing, then word timing, before falling back to line-synced sources.
    #[serde(default = "default_true")]
    pub find_word_timing: bool,
    /// Comma-separated provider names to skip for this fetch (automatic lyric repair).
    #[serde(default)]
    pub exclude_providers: String,
}

/// Configuration JSON accepted by `vn_lyrics_configure_subtitles`.
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct SubtitleConfigJson {
    /// Preferred BCP-47 subtitle language code.
    pub preferred_language: String,
    /// Allow auto-generated (ASR) caption tracks as fallback.
    pub allow_auto_generated: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub(crate) struct LyricsCacheKey {
    track: String,
    artist: String,
    album: String,
    duration_seconds: i64,
    providers: String,
    spotify_track_id: String,
    youtube_video_id: String,
    find_word_timing: bool,
    exclude_providers: String,
}

#[derive(Debug, Clone)]
pub(crate) struct LyricsCacheEntry {
    pub(crate) provider: String,
    pub(crate) lyrics: ParsedLyrics,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct DiskLyricsEntry {
    version: u32,
    track: String,
    artist: String,
    album: String,
    duration_seconds: i64,
    provider: String,
    sync_tier: String,
    confidence: String,
    saved_unix_secs: u64,
    lyrics: ParsedLyrics,
}

fn fnv_mix(hash: &mut u64, bytes: &[u8]) {
    for &byte in bytes {
        *hash ^= u64::from(byte);
        *hash = hash.wrapping_mul(1_099_511_628_211);
    }
}

fn disk_cache_hash(key: &LyricsCacheKey) -> u64 {
    let mut hash = 1_469_598_103_934_665_603u64;
    fnv_mix(&mut hash, key.track.trim().to_lowercase().as_bytes());
    fnv_mix(&mut hash, b"\n");
    fnv_mix(&mut hash, key.artist.trim().to_lowercase().as_bytes());
    fnv_mix(&mut hash, b"\n");
    fnv_mix(&mut hash, key.album.trim().to_lowercase().as_bytes());
    fnv_mix(&mut hash, b"\n");
    fnv_mix(&mut hash, key.duration_seconds.to_string().as_bytes());
    hash
}

fn disk_cache_dir() -> Option<PathBuf> {
    let appdata = std::env::var_os("APPDATA")?;
    if appdata.is_empty() {
        return None;
    }
    Some(PathBuf::from(appdata).join("V-Notch").join("lyrics_cache"))
}

fn disk_cache_path_in(dir: &Path, key: &LyricsCacheKey) -> PathBuf {
    dir.join(format!("{:016x}.json", disk_cache_hash(key)))
}

fn sync_tier_name(lyrics: &ParsedLyrics) -> String {
    classify_sync_tier(lyrics, false).map_or_else(
        || "none".to_owned(),
        |tier| format!("{tier:?}").to_ascii_lowercase(),
    )
}

fn confidence_name(lyrics: &ParsedLyrics, duration_seconds: i64) -> String {
    candidate_match_confidence(lyrics, duration_seconds).map_or_else(
        || "none".to_owned(),
        |grade| format!("{grade:?}").to_ascii_lowercase(),
    )
}

fn disk_cache_read_at(dir: &Path, key: &LyricsCacheKey) -> Option<LyricsCacheEntry> {
    let path = disk_cache_path_in(dir, key);
    let meta = fs::metadata(&path).ok()?;
    if meta.len() > DISK_CACHE_MAX_ENTRY_BYTES {
        return None;
    }
    let bytes = fs::read(&path).ok()?;
    let disk: DiskLyricsEntry = serde_json::from_slice(&bytes).ok()?;
    if disk.version != DISK_CACHE_VERSION
        || disk.lyrics.lines.is_empty()
        || disk.duration_seconds != key.duration_seconds
        || !disk.track.eq_ignore_ascii_case(key.track.trim())
        || !disk.artist.eq_ignore_ascii_case(key.artist.trim())
        || !disk.album.eq_ignore_ascii_case(key.album.trim())
    {
        return None;
    }
    Some(LyricsCacheEntry {
        provider: disk.provider,
        lyrics: disk.lyrics,
    })
}

fn disk_cache_write_at(dir: &Path, key: &LyricsCacheKey, entry: &LyricsCacheEntry) -> bool {
    if entry.lyrics.lines.is_empty() || fs::create_dir_all(dir).is_err() {
        return false;
    }
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |duration| duration.as_secs());
    let disk = DiskLyricsEntry {
        version: DISK_CACHE_VERSION,
        track: key.track.trim().to_owned(),
        artist: key.artist.trim().to_owned(),
        album: key.album.trim().to_owned(),
        duration_seconds: key.duration_seconds,
        provider: entry.provider.clone(),
        sync_tier: sync_tier_name(&entry.lyrics),
        confidence: confidence_name(&entry.lyrics, key.duration_seconds),
        saved_unix_secs: now,
        lyrics: entry.lyrics.clone(),
    };
    let Ok(bytes) = serde_json::to_vec(&disk) else {
        return false;
    };
    if bytes.len() as u64 > DISK_CACHE_MAX_ENTRY_BYTES {
        return false;
    }
    let path = disk_cache_path_in(dir, key);
    let tmp = path.with_extension("json.tmp");
    if fs::write(&tmp, &bytes).is_err() {
        return false;
    }
    let _ = fs::remove_file(&path);
    if fs::rename(&tmp, &path).is_err() {
        let _ = fs::remove_file(&tmp);
        return false;
    }
    prune_disk_cache(dir);
    true
}

fn prune_disk_cache(dir: &Path) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<(PathBuf, SystemTime, u64)> = Vec::new();
    let mut total_bytes = 0u64;
    for entry in entries.flatten() {
        let path = entry.path();
        if path.extension().and_then(|ext| ext.to_str()) != Some("json") {
            continue;
        }
        let Ok(meta) = entry.metadata() else {
            continue;
        };
        if !meta.is_file() {
            continue;
        }
        let modified = meta.modified().unwrap_or(UNIX_EPOCH);
        total_bytes = total_bytes.saturating_add(meta.len());
        files.push((path, modified, meta.len()));
    }
    if files.len() <= DISK_CACHE_MAX_ENTRIES && total_bytes <= DISK_CACHE_MAX_BYTES {
        return;
    }
    files.sort_by_key(|(_, modified, _)| *modified);
    let mut count = files.len();
    for (path, _, len) in files {
        if count <= DISK_CACHE_MAX_ENTRIES && total_bytes <= DISK_CACHE_MAX_BYTES {
            break;
        }
        if fs::remove_file(&path).is_ok() {
            count = count.saturating_sub(1);
            total_bytes = total_bytes.saturating_sub(len);
        }
    }
}

fn disk_cache_read(key: &LyricsCacheKey) -> Option<LyricsCacheEntry> {
    disk_cache_dir().and_then(|dir| disk_cache_read_at(&dir, key))
}

fn disk_cache_write(key: &LyricsCacheKey, entry: &LyricsCacheEntry) -> bool {
    disk_cache_dir().is_some_and(|dir| disk_cache_write_at(&dir, key, entry))
}

fn lyrics_entry_rank(
    key: &LyricsCacheKey,
    entry: &LyricsCacheEntry,
) -> (LyricsMatchConfidence, LyricsSyncTier) {
    let confidence = candidate_match_confidence(&entry.lyrics, key.duration_seconds)
        .unwrap_or(LyricsMatchConfidence::Unverified);
    let tier = lyrics_entry_tier(key, entry);
    (confidence, tier)
}

fn lyrics_entry_tier(key: &LyricsCacheKey, entry: &LyricsCacheEntry) -> LyricsSyncTier {
    let detected = classify_sync_tier(&entry.lyrics, false).unwrap_or(LyricsSyncTier::Line);
    if key.find_word_timing || detected < LyricsSyncTier::Line {
        detected
    } else {
        LyricsSyncTier::Syllable
    }
}

fn pick_winner_with_saved(
    key: &LyricsCacheKey,
    saved: Option<LyricsCacheEntry>,
    fresh: Option<LyricsCacheEntry>,
) -> Option<LyricsCacheEntry> {
    match (saved, fresh) {
        (Some(saved), Some(fresh)) => {
            if lyrics_entry_rank(key, &fresh) > lyrics_entry_rank(key, &saved) {
                Some(fresh)
            } else {
                Some(saved)
            }
        }
        (Some(saved), None) => Some(saved),
        (None, fresh) => fresh,
    }
}

#[derive(Debug, Clone, Default)]
struct ProviderHealth {
    consecutive_failures: u32,
    cooldown_until: Option<Instant>,
}

fn cooldown_for_failures(consecutive_failures: u32) -> Duration {
    let shift = consecutive_failures
        .saturating_sub(1)
        .min(PROVIDER_COOLDOWN_MAX_SHIFT);
    let secs = PROVIDER_COOLDOWN_BASE_SECS
        .saturating_mul(1u64 << shift)
        .min(PROVIDER_COOLDOWN_MAX_SECS);
    Duration::from_secs(secs)
}

#[derive(Debug, Clone)]
struct SubtitleCacheEntry {
    language: String,
    is_auto_generated: bool,
    lyrics: ParsedLyrics,
}

/// Native async lyrics + `YouTube` subtitle coordinator (`LyricsService`).
pub struct LyricsSessionHost {
    cache: Mutex<BoundedLruCache<LyricsCacheKey, LyricsCacheEntry>>,
    in_flight: Mutex<HashMap<LyricsCacheKey, Vec<u64>>>,
    sub_cache: Mutex<BoundedLruCache<String, SubtitleCacheEntry>>,
    sub_in_flight: Mutex<HashMap<String, Vec<u64>>>,
    provider_health: Mutex<HashMap<u8, ProviderHealth>>,
    subtitle_cfg: Mutex<SubtitleConfigJson>,
    mxm_token: tokio::sync::Mutex<(String, Option<Instant>)>,
    pub(crate) queue: Arc<EventQueue<MediaEvent>>,
}

impl LyricsSessionHost {
    /// Creates a new [`LyricsSessionHost`] bound to `session_handle` and `cache_capacity`.
    #[must_use]
    pub fn new(session_handle: i64, cache_capacity: u32) -> Self {
        let cap = usize::try_from(cache_capacity.clamp(1, 256)).unwrap_or(64);
        Self {
            cache: Mutex::new(BoundedLruCache::new(cap)),
            in_flight: Mutex::new(HashMap::new()),
            sub_cache: Mutex::new(BoundedLruCache::new(cap)),
            sub_in_flight: Mutex::new(HashMap::new()),
            provider_health: Mutex::new(HashMap::new()),
            subtitle_cfg: Mutex::new(SubtitleConfigJson::default()),
            mxm_token: tokio::sync::Mutex::new((String::new(), None)),
            queue: resolve_media_queue(session_handle),
        }
    }

    /// Updates subtitle language preference configuration.
    ///
    /// # Errors
    /// Returns [`VnCoreError::InvalidArg`] if `config_json` is malformed UTF-8/JSON.
    pub fn configure_subtitles(&self, config_json: &[u8]) -> Result<(), VnCoreError> {
        let cfg: SubtitleConfigJson = serde_json::from_slice(config_json)
            .map_err(|_| VnCoreError::InvalidArg("invalid subtitle config JSON"))?;
        *self.subtitle_cfg.lock() = cfg;
        Ok(())
    }

    /// Schedules an asynchronous lyrics fetch, returning a monotonic `job_id`.
    ///
    /// # Errors
    /// Returns [`VnCoreError::InvalidArg`] if `req_json` is invalid or `title` is empty.
    pub fn fetch_lyrics_async(self: &Arc<Self>, req_json: &[u8]) -> Result<u64, VnCoreError> {
        let req: LyricsFetchRequestJson = serde_json::from_slice(req_json)
            .map_err(|_| VnCoreError::InvalidArg("invalid lyrics fetch request JSON"))?;
        if req.title.trim().is_empty() {
            return Err(VnCoreError::InvalidArg("lyrics title must not be empty"));
        }
        let job_id = next_job_id();
        let key = build_cache_key(&req);
        if let Some(hit) = self.cache.lock().get(&key).cloned() {
            let _ = self.queue.push(MediaEvent::LyricsCompleted {
                job_id,
                provider: hit.provider,
                lyrics: Some(hit.lyrics),
            });
            return Ok(job_id);
        }
        let disk_hit = if key.exclude_providers.is_empty() {
            disk_cache_read(&key)
        } else {
            None
        };
        if let Some(ref hit) = disk_hit {
            // Show the saved record at once; the network race can still replace it
            // only when it finds a clearly better record.
            let _ = self.queue.push(MediaEvent::LyricsPreview {
                job_id,
                provider: hit.provider.clone(),
                lyrics: hit.lyrics.clone(),
            });
        }
        if self.try_coalesce_lyrics(&key, job_id) {
            return Ok(job_id);
        }
        let rt = runtime()?;
        let this = Arc::clone(self);
        rt.spawn(async move {
            this.execute_lyrics_fetch(key, req, disk_hit).await;
        });
        Ok(job_id)
    }

    fn try_coalesce_lyrics(&self, key: &LyricsCacheKey, job_id: u64) -> bool {
        let mut flight = self.in_flight.lock();
        if let Some(waiters) = flight.get_mut(key) {
            waiters.push(job_id);
            return true;
        }
        flight.insert(key.clone(), vec![job_id]);
        false
    }

    /// Returns the media event queue for this session host.
    #[must_use]
    pub(crate) fn queue(&self) -> &Arc<EventQueue<MediaEvent>> {
        &self.queue
    }

    /// Schedules an asynchronous audio alignment against a studio reference track.
    ///
    /// # Errors
    /// Returns [`VnCoreError::InvalidArg`] if `req_json` is invalid or required fields are empty.
    pub fn fetch_audio_align_async(self: &Arc<Self>, req_json: &[u8]) -> Result<u64, VnCoreError> {
        super::audio_align::start_audio_align_async(self, req_json)
    }

    /// Schedules an asynchronous `YouTube` subtitle fetch with single-flight coalescing.
    ///
    /// # Errors
    /// Returns [`VnCoreError::InvalidArg`] if `video_id` is empty.
    pub fn fetch_subtitles_async(
        self: &Arc<Self>,
        video_id: &str,
        force: bool,
    ) -> Result<u64, VnCoreError> {
        let trimmed = video_id.trim();
        if trimmed.is_empty() {
            return Err(VnCoreError::InvalidArg("video_id must not be empty"));
        }
        let job_id = next_job_id();
        let vid = trimmed.to_owned();
        let cfg = self.subtitle_cfg.lock().clone();
        let cache_key = format!(
            "{}|{}|{}",
            vid, cfg.preferred_language, cfg.allow_auto_generated
        );
        if self.try_serve_or_coalesce_subtitles((&cache_key, &vid), job_id, force) {
            return Ok(job_id);
        }
        let rt = runtime()?;
        let this = Arc::clone(self);
        rt.spawn(async move {
            this.execute_subtitles_fetch(cache_key, vid, cfg).await;
        });
        Ok(job_id)
    }

    fn try_serve_or_coalesce_subtitles(
        &self,
        keys: (&str, &str),
        job_id: u64,
        force: bool,
    ) -> bool {
        let (cache_key, vid) = keys;
        let key_owned = cache_key.to_owned();
        if force {
            self.sub_cache.lock().remove(&key_owned);
            return self.enqueue_sub_waiter(key_owned, job_id);
        }
        if let Some(hit) = self.sub_cache.lock().get(&key_owned).cloned() {
            let _ = self.queue.push(MediaEvent::SubtitlesCompleted {
                job_id,
                video_id: vid.to_owned(),
                language: hit.language,
                is_auto_generated: hit.is_auto_generated,
                lyrics: Some(hit.lyrics),
            });
            return true;
        }
        self.enqueue_sub_waiter(key_owned, job_id)
    }

    fn enqueue_sub_waiter(&self, key_owned: String, job_id: u64) -> bool {
        let mut flight = self.sub_in_flight.lock();
        if let Some(waiters) = flight.get_mut(&key_owned) {
            waiters.push(job_id);
            return true;
        }
        flight.insert(key_owned, vec![job_id]);
        false
    }

    async fn execute_lyrics_fetch(
        self: Arc<Self>,
        key: LyricsCacheKey,
        req: LyricsFetchRequestJson,
        disk_hit: Option<LyricsCacheEntry>,
    ) {
        let order = self.active_provider_order(&req);
        let sub_cfg = self.subtitle_cfg.lock().clone();
        let ctx = Arc::new(SharedLookupContext::new(
            Arc::clone(&self),
            req,
            key.spotify_track_id.clone(),
            sub_cfg,
        ));
        let fresh = run_parallel_lyrics_race(&self, &key, &order, &ctx).await;
        let winner = pick_winner_with_saved(&key, disk_hit, fresh);
        if let Some(ref hit) = winner {
            self.cache.lock().insert(key.clone(), hit.clone());
            let _ = disk_cache_write(&key, hit);
        }
        self.notify_lyrics_waiters(&key, winner.as_ref());
    }

    pub(crate) fn notify_lyrics_preview(&self, key: &LyricsCacheKey, entry: &LyricsCacheEntry) {
        let waiters = self.in_flight.lock().get(key).cloned().unwrap_or_default();
        for job_id in waiters {
            let _ = self.queue.push(MediaEvent::LyricsPreview {
                job_id,
                provider: entry.provider.clone(),
                lyrics: entry.lyrics.clone(),
            });
        }
    }

    fn notify_lyrics_waiters(&self, key: &LyricsCacheKey, resolved: Option<&LyricsCacheEntry>) {
        let waiters = self.in_flight.lock().remove(key).unwrap_or_default();
        for job_id in waiters {
            let (provider, lyrics) = resolved.map_or_else(
                || (String::new(), None),
                |e| (e.provider.clone(), Some(e.lyrics.clone())),
            );
            let _ = self.queue.push(MediaEvent::LyricsCompleted {
                job_id,
                provider,
                lyrics,
            });
        }
    }

    async fn execute_subtitles_fetch(
        self: Arc<Self>,
        cache_key: String,
        vid: String,
        cfg: SubtitleConfigJson,
    ) {
        let result = fetch_youtube_subtitles(&vid, &cfg).await;
        if let Some((ref lang, is_auto, Some(ref parsed))) = result
            && !parsed.lines.is_empty()
        {
            self.sub_cache.lock().insert(
                cache_key.clone(),
                SubtitleCacheEntry {
                    language: lang.clone(),
                    is_auto_generated: is_auto,
                    lyrics: parsed.clone(),
                },
            );
        }
        let waiters = self
            .sub_in_flight
            .lock()
            .remove(&cache_key)
            .unwrap_or_default();
        let (language, is_auto_generated, lyrics) = result.unwrap_or_default();
        for job_id in waiters {
            let _ = self.queue.push(MediaEvent::SubtitlesCompleted {
                job_id,
                video_id: vid.clone(),
                language: language.clone(),
                is_auto_generated,
                lyrics: lyrics.clone(),
            });
        }
    }

    pub(crate) async fn get_or_fetch_mxm_token(&self, client: &Client) -> Option<String> {
        let mut guard = self.mxm_token.lock().await;
        if !guard.0.is_empty()
            && guard
                .1
                .is_some_and(|exp| exp > Instant::now() + Duration::from_secs(60))
        {
            return Some(guard.0.clone());
        }
        let tok = fetch_musixmatch_token(client).await?;
        guard.0.clone_from(&tok);
        guard.1 = Some(Instant::now() + Duration::from_secs(540));
        Some(tok)
    }

    fn is_in_cooldown(&self, provider_idx: u8) -> bool {
        let now = Instant::now();
        self.provider_health
            .lock()
            .get(&provider_idx)
            .and_then(|health| health.cooldown_until)
            .is_some_and(|until| now < until)
    }

    pub(crate) fn record_provider_success(&self, provider_idx: u8) {
        let mut health = self.provider_health.lock();
        if let Some(entry) = health.get_mut(&provider_idx) {
            entry.consecutive_failures = 0;
            entry.cooldown_until = None;
        }
    }

    pub(crate) fn mark_cooldown(&self, provider_idx: u8) {
        let mut health = self.provider_health.lock();
        let entry = health.entry(provider_idx).or_default();
        entry.consecutive_failures = entry.consecutive_failures.saturating_add(1);
        entry.cooldown_until = Some(Instant::now() + cooldown_for_failures(entry.consecutive_failures));
    }

    fn active_provider_order(&self, req: &LyricsFetchRequestJson) -> Vec<u8> {
        let excluded: Vec<String> = req
            .exclude_providers
            .split(',')
            .map(|name| name.trim().to_ascii_lowercase())
            .filter(|name| !name.is_empty())
            .collect();
        parse_provider_order(
            (!req.provider_order.is_empty()).then_some(req.provider_order.as_str()),
        )
        .into_iter()
        .filter(|&idx| !self.is_in_cooldown(idx))
        .filter(|&idx| {
            LyricsProvider::from_index(idx).is_some_and(|provider| {
                !excluded
                    .iter()
                    .any(|name| name.eq_ignore_ascii_case(provider.as_str()))
            })
        })
        .collect()
    }
}

struct ParallelRaceCoordinator<'a> {
    host: &'a LyricsSessionHost,
    key: &'a LyricsCacheKey,
    arb: LyricsRaceArbiter<LyricsCacheEntry>,
    word_timing: bool,
    duration_known: bool,
    previewed: bool,
    word_deadline: Option<tokio::time::Instant>,
    word_grace_elapsed: bool,
    fit_deadline: Option<tokio::time::Instant>,
    fit_grace_elapsed: bool,
}

impl<'a> ParallelRaceCoordinator<'a> {
    fn new(
        host: &'a LyricsSessionHost,
        key: &'a LyricsCacheKey,
        order: &[u8],
        word_timing: bool,
    ) -> Self {
        Self {
            host,
            key,
            arb: LyricsRaceArbiter::new(order),
            word_timing,
            duration_known: key.duration_seconds > 0,
            previewed: false,
            word_deadline: None,
            word_grace_elapsed: false,
            fit_deadline: None,
            fit_grace_elapsed: false,
        }
    }

    fn handle_task_done(
        &mut self,
        rank_pos: usize,
        provider_idx: u8,
        out: ProviderOutcome,
    ) -> bool {
        let hit = match out {
            ProviderOutcome::Hit(ProviderHit { mut tier, entry }) => {
                match candidate_match_confidence(&entry.lyrics, self.key.duration_seconds) {
                    Some(confidence) => {
                        tier = classify_sync_tier(&entry.lyrics, tier == LyricsSyncTier::Plain)
                            .map_or(tier, |detected| tier.max(detected));
                        if !self.word_timing && tier >= LyricsSyncTier::Line {
                            tier = LyricsSyncTier::Syllable;
                        }
                        Some((confidence, tier, entry))
                    }
                    None => None,
                }
            }
            ProviderOutcome::Cooldown => {
                self.host.mark_cooldown(provider_idx);
                None
            }
            ProviderOutcome::Miss => {
                self.host.record_provider_success(provider_idx);
                None
            }
        };
        let upgraded = match hit {
            Some((confidence, tier, entry)) => {
                self.host.record_provider_success(provider_idx);
                self.arb
                    .record_graded_outcome(rank_pos, confidence, Some((tier, entry)))
            }
            None => self.arb.record_graded_outcome(
                rank_pos,
                LyricsMatchConfidence::Unverified,
                None,
            ),
        };
        self.maybe_emit_preview(upgraded);
        if self.arb.should_arm_word_grace()
            && self.word_deadline.is_none()
            && !self.word_grace_elapsed
        {
            self.word_deadline = Some(tokio::time::Instant::now() + WORD_TIEBREAK_GRACE);
        }
        if self.duration_known
            && !self.fit_grace_elapsed
            && self.fit_deadline.is_none()
            && self.arb.best_confidence() == Some(LyricsMatchConfidence::Verified)
        {
            self.fit_deadline = Some(tokio::time::Instant::now() + FIT_TIEBREAK_GRACE);
        }
        let grace_done = self.word_grace_elapsed
            || self
                .word_deadline
                .is_some_and(|dl| tokio::time::Instant::now() >= dl);
        self.can_finalize(grace_done)
    }

    fn can_finalize(&self, grace_done: bool) -> bool {
        if self.duration_known
            && !self.fit_grace_elapsed
            && self.arb.best_confidence() == Some(LyricsMatchConfidence::Verified)
        {
            return false;
        }
        self.arb
            .can_finalize_with_confidence(grace_done, self.duration_known)
    }

    fn best_is_preview_worthy(&self) -> bool {
        !self.duration_known
            || self
                .arb
                .best_confidence()
                .is_some_and(|confidence| confidence >= LyricsMatchConfidence::Verified)
    }

    fn needs_more_providers(&self) -> bool {
        if !self.arb.has_syllable_hit() {
            return true;
        }
        self.duration_known
            && self
                .arb
                .best_confidence()
                .is_some_and(|confidence| confidence < LyricsMatchConfidence::Exact)
    }

    fn maybe_emit_preview(&mut self, upgraded: bool) {
        if !self.word_timing || !upgraded || self.previewed {
            return;
        }
        if let Some((tier, entry)) = self.arb.best_ref()
            && tier >= LyricsSyncTier::Line
            && tier < LyricsSyncTier::Syllable
            && self.best_is_preview_worthy()
            && !self.can_finalize(false)
        {
            self.previewed = true;
            self.host.notify_lyrics_preview(self.key, entry);
        }
    }
}

async fn run_parallel_lyrics_race(
    host: &LyricsSessionHost,
    key: &LyricsCacheKey,
    order: &[u8],
    ctx: &Arc<SharedLookupContext>,
) -> Option<LyricsCacheEntry> {
    if order.is_empty() {
        return None;
    }
    let mut coord = ParallelRaceCoordinator::new(host, key, order, ctx.req.find_word_timing);
    let mut set = tokio::task::JoinSet::new();
    let wave1_end = order.len().min(WAVE_1_CONCURRENCY);
    spawn_provider_range(&mut set, order, 0..wave1_end, ctx);
    let mut wave2_spawned = wave1_end >= order.len();
    let wave2_at = tokio::time::Instant::now() + WAVE_2_DELAY;

    while !set.is_empty() || !wave2_spawned {
        if step_parallel_race(
            &mut set,
            &mut coord,
            (order, wave1_end, ctx, wave2_at),
            &mut wave2_spawned,
        )
        .await
        {
            set.abort_all();
            break;
        }
    }
    coord.arb.into_best().map(|(_, entry)| entry)
}

async fn step_parallel_race(
    set: &mut tokio::task::JoinSet<(usize, u8, ProviderOutcome)>,
    coord: &mut ParallelRaceCoordinator<'_>,
    wave_cfg: (
        &[u8],
        usize,
        &Arc<SharedLookupContext>,
        tokio::time::Instant,
    ),
    wave2_spawned: &mut bool,
) -> bool {
    let (order, wave1_end, ctx, wave2_at) = wave_cfg;
    let grace_at = coord.word_deadline;
    let fit_at = coord.fit_deadline;
    tokio::select! {
        res = set.join_next(), if !set.is_empty() => {
            if let Some(Ok((pos, p_idx, out))) = res {
                return coord.handle_task_done(pos, p_idx, out);
            }
            false
        }
        () = sleep_until_some(grace_at), if grace_at.is_some() => {
            coord.word_grace_elapsed = true;
            coord.word_deadline = None;
            coord.can_finalize(true)
        }
        () = sleep_until_some(fit_at), if fit_at.is_some() => {
            coord.fit_grace_elapsed = true;
            coord.fit_deadline = None;
            let grace_done = coord.word_grace_elapsed
                || coord
                    .word_deadline
                    .is_some_and(|dl| tokio::time::Instant::now() >= dl);
            coord.can_finalize(grace_done)
        }
        () = tokio::time::sleep_until(wave2_at), if !*wave2_spawned => {
            *wave2_spawned = true;
            if coord.needs_more_providers() {
                spawn_provider_range(set, order, wave1_end..order.len(), ctx);
            }
            false
        }
    }
}

async fn sleep_until_some(deadline: Option<tokio::time::Instant>) {
    if let Some(dl) = deadline {
        tokio::time::sleep_until(dl).await;
    }
}

fn spawn_provider_range(
    set: &mut tokio::task::JoinSet<(usize, u8, ProviderOutcome)>,
    order: &[u8],
    range: std::ops::Range<usize>,
    ctx: &Arc<SharedLookupContext>,
) {
    for rank_pos in range {
        let provider_idx = order[rank_pos];
        let ctx_c = Arc::clone(ctx);
        set.spawn(async move {
            let out = try_fetch_from_provider(provider_idx, &ctx_c).await;
            (rank_pos, provider_idx, out)
        });
    }
}

fn build_cache_key(req: &LyricsFetchRequestJson) -> LyricsCacheKey {
    let raw_order = (!req.provider_order.trim().is_empty()).then_some(req.provider_order.as_str());
    let normalized = normalize_provider_order(raw_order).join(",");
    let spotify_id = spotify_extract_track_id(req.spotify_track_id.trim())
        .unwrap_or("")
        .to_owned();
    LyricsCacheKey {
        track: req.title.trim().to_owned(),
        artist: req.artist.trim().to_owned(),
        album: req.album.trim().to_owned(),
        duration_seconds: req.duration_seconds,
        providers: normalized,
        spotify_track_id: spotify_id,
        youtube_video_id: req.youtube_video_id.trim().to_owned(),
        find_word_timing: req.find_word_timing,
        exclude_providers: req
            .exclude_providers
            .split(',')
            .map(|name| name.trim().to_ascii_lowercase())
            .filter(|name| !name.is_empty())
            .collect::<Vec<_>>()
            .join(","),
    }
}

pub(crate) async fn fetch_youtube_subtitles(
    video_id: &str,
    cfg: &SubtitleConfigJson,
) -> Option<(String, bool, Option<ParsedLyrics>)> {
    let client = http_client().ok()?;
    let candidates = fetch_ordered_youtube_tracks(client, video_id, cfg).await;
    for track in candidates {
        if let Some(cues) = try_fetch_caption_track(client, &track).await {
            return Some((track.language_code, track.is_auto_generated, Some(cues)));
        }
    }
    None
}

async fn try_fetch_caption_track(
    client: &Client,
    track: &YoutubeSubtitleTrack,
) -> Option<ParsedLyrics> {
    if !is_allowed_caption_base_url(&track.base_url) {
        return None;
    }
    let clean_url = strip_fmt_srv3(&track.base_url);
    if !is_allowed_caption_base_url(&clean_url) {
        return None;
    }
    let resp = client
        .get(&clean_url)
        .timeout(TIMEOUT_YT_SUBTITLES)
        .send()
        .await
        .ok()?;
    if !resp.status().is_success() {
        return None;
    }
    let bytes = read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES).await?;
    let cues = parse_youtube_caption_bytes(&bytes)?;
    (!cues.lines.is_empty()).then_some(cues)
}

fn parse_youtube_caption_bytes(bytes: &[u8]) -> Option<ParsedLyrics> {
    let trimmed = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    if !is_json3_caption_bytes(trimmed) {
        return parse_lyrics(trimmed, false, LyricFormatKind::YouTubeXml).ok();
    }
    let text = std::str::from_utf8(trimmed).ok()?;
    let payload = parse_youtube_payload(YoutubeParseKind::Json3Cues, text).ok()?;
    let mut out = ParsedLyrics::default();
    for row in payload.rows {
        let off = u32::try_from(out.text.len()).ok()?;
        let len = u32::try_from(row.fields[0].len()).ok()?;
        out.text.push_str(&row.fields[0]);
        out.lines.push(ParsedLyricLine {
            start_ticks: row.ticks,
            utf8_offset: off,
            utf8_len: len,
            word_offset: 0,
            word_count: 0,
        });
    }
    Some(out)
}

async fn fetch_ordered_youtube_tracks(
    client: &Client,
    video_id: &str,
    cfg: &SubtitleConfigJson,
) -> Vec<YoutubeSubtitleTrack> {
    let payload = serde_json::json!({
        "videoId": video_id,
        "context": { "client": { "clientName": "ANDROID", "clientVersion": "20.10.38" } }
    });
    let Ok(resp) = client
        .post("https://www.youtube.com/youtubei/v1/player")
        .timeout(TIMEOUT_YT_SUBTITLES)
        .json(&payload)
        .send()
        .await
    else {
        return Vec::new();
    };
    if !resp.status().is_success() {
        return Vec::new();
    }
    let Some(bytes) = read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES).await else {
        return Vec::new();
    };
    let Ok(text) = std::str::from_utf8(&bytes) else {
        return Vec::new();
    };
    filter_and_order_tracks(text, cfg)
}

fn filter_and_order_tracks(text: &str, cfg: &SubtitleConfigJson) -> Vec<YoutubeSubtitleTrack> {
    let Ok(parsed_yt) = parse_youtube_payload(YoutubeParseKind::InnerTubePlayer, text) else {
        return Vec::new();
    };
    let eligible: Vec<YoutubeSubtitleTrack> = parsed_yt
        .subtitle_tracks
        .into_iter()
        .filter(|t| cfg.allow_auto_generated || !t.is_auto_generated)
        .collect();
    order_subtitle_tracks(&eligible, &cfg.preferred_language)
        .into_iter()
        .cloned()
        .collect()
}

fn strip_fmt_srv3(url: &str) -> String {
    let mut out = url.to_owned();
    while let Some(pos) = out.to_ascii_lowercase().find("&fmt=srv3") {
        out.replace_range(pos..pos + 9, "");
    }
    out
}

fn is_json3_caption_bytes(bytes: &[u8]) -> bool {
    let trimmed = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    let first = trimmed.iter().copied().find(|b| !b.is_ascii_whitespace());
    matches!(first, Some(b'{' | b'['))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn karaoke_race_upgrades_words_to_syllables_but_respects_line_only_mode() {
        let req = LyricsFetchRequestJson {
            title: "Song".to_owned(),
            artist: String::new(),
            album: String::new(),
            duration_seconds: 3,
            provider_order: String::new(),
            spotify_track_id: String::new(),
            youtube_video_id: String::new(),
            find_word_timing: true,
            exclude_providers: String::new(),
        };
        let host = LyricsSessionHost::new(0, 4);
        let key = build_cache_key(&req);
        let [line, word, syllable] = race_lyric_fixture();
        for word_timing in [true, false] {
            let mut coordinator = ParallelRaceCoordinator::new(&host, &key, &[0, 16], word_timing);
            let completed = coordinator.handle_task_done(
                0,
                0,
                word_hit(
                    "word",
                    if word_timing {
                        word.clone()
                    } else {
                        line.clone()
                    },
                ),
            );
            assert_eq!(completed, !word_timing);
            if word_timing {
                assert_syllable_upgrade(&mut coordinator, &syllable);
            }
        }
    }

    fn race_lyric_fixture() -> [ParsedLyrics; 3] {
        let line = parse_lyrics(b"[00:01.00]sun shine", false, LyricFormatKind::Lrc).unwrap();
        let word = parse_lyrics(
            b"[00:01.00]<00:01.00>sun <00:01.50>shine",
            false,
            LyricFormatKind::Lrc,
        )
        .unwrap();
        let syllable = parse_lyrics(
            b"[00:01.00]<00:01.00>sun<00:01.50>shine",
            false,
            LyricFormatKind::Lrc,
        )
        .unwrap();
        [line, word, syllable]
    }

    fn word_hit(provider: &str, lyrics: ParsedLyrics) -> ProviderOutcome {
        ProviderOutcome::Hit(ProviderHit {
            tier: LyricsSyncTier::Word,
            entry: LyricsCacheEntry {
                provider: provider.to_owned(),
                lyrics,
            },
        })
    }

    fn assert_syllable_upgrade(
        coordinator: &mut ParallelRaceCoordinator<'_>,
        syllable: &ParsedLyrics,
    ) {
        assert!(coordinator.word_deadline.is_none());
        assert!(coordinator.handle_task_done(1, 16, word_hit("syllable", syllable.clone())));
        assert_eq!(
            coordinator
                .arb
                .best_ref()
                .map(|(tier, entry)| (tier, entry.provider.as_str())),
            Some((LyricsSyncTier::Syllable, "syllable"))
        );
    }

    #[test]
    fn verified_line_beats_partial_syllable_and_waits_for_pending_provider() {
        let req = LyricsFetchRequestJson {
            title: "Song".to_owned(),
            artist: String::new(),
            album: String::new(),
            duration_seconds: 300,
            provider_order: String::new(),
            spotify_track_id: String::new(),
            youtube_video_id: String::new(),
            find_word_timing: true,
            exclude_providers: String::new(),
        };
        let host = LyricsSessionHost::new(0, 4);
        let key = build_cache_key(&req);
        let partial_syllable = parse_lyrics(
            b"[04:10.00]<04:10.00>sun<04:10.50>shine",
            false,
            LyricFormatKind::Lrc,
        )
        .unwrap();
        let verified_line =
            parse_lyrics(b"[05:00.00]end here", false, LyricFormatKind::Lrc).unwrap();
        let mut coordinator = ParallelRaceCoordinator::new(&host, &key, &[16, 13], true);
        assert!(!coordinator.handle_task_done(
            0,
            16,
            word_hit("qobuzify-partial", partial_syllable),
        ));
        assert_eq!(
            coordinator.arb.best_ref().map(|(tier, entry)| (tier, entry.provider.as_str())),
            Some((LyricsSyncTier::Syllable, "qobuzify-partial"))
        );
        assert!(!coordinator.previewed);
        assert!(coordinator.handle_task_done(
            1,
            13,
            ProviderOutcome::Hit(ProviderHit {
                tier: LyricsSyncTier::Line,
                entry: LyricsCacheEntry {
                    provider: "lrclib-verified".to_owned(),
                    lyrics: verified_line,
                },
            }),
        ));
        assert_eq!(
            coordinator.arb.best_ref().map(|(tier, entry)| (tier, entry.provider.as_str())),
            Some((LyricsSyncTier::Line, "lrclib-verified"))
        );
    }

    #[test]
    fn verified_syllable_waits_briefly_for_closer_duration_line() {
        let req = fetch_req("Duvet", "Bôa", "", 212);
        let host = LyricsSessionHost::new(0, 4);
        let key = build_cache_key(&req);
        let verified_syllable = parse_lyrics(
            b"[03:19.80]<03:19.80>end",
            false,
            LyricFormatKind::Lrc,
        )
        .unwrap();
        let exact_line =
            parse_lyrics(b"[03:24.50]end here", false, LyricFormatKind::Lrc).unwrap();
        let mut coordinator = ParallelRaceCoordinator::new(&host, &key, &[16, 13], true);
        assert!(!coordinator.handle_task_done(
            0,
            16,
            word_hit("old-syllable", verified_syllable),
        ));
        assert_eq!(
            coordinator.arb.best_confidence(),
            Some(LyricsMatchConfidence::Verified)
        );
        assert!(!coordinator.can_finalize(false));
        assert!(coordinator.needs_more_providers());
        assert!(coordinator.fit_deadline.is_some());
        assert!(coordinator.handle_task_done(
            1,
            13,
            ProviderOutcome::Hit(ProviderHit {
                tier: LyricsSyncTier::Line,
                entry: LyricsCacheEntry {
                    provider: "lrclib-near".to_owned(),
                    lyrics: exact_line,
                },
            }),
        ));
        assert_eq!(
            coordinator.arb.best_confidence(),
            Some(LyricsMatchConfidence::Exact)
        );
        assert_eq!(
            coordinator
                .arb
                .best_ref()
                .map(|(tier, entry)| (tier, entry.provider.as_str())),
            Some((LyricsSyncTier::Line, "lrclib-near"))
        );
    }

    #[test]
    fn strips_fmt_srv3_and_detects_json3_or_xml() {
        assert_eq!(
            strip_fmt_srv3("https://www.youtube.com/api/timedtext?v=1&FMT=SRV3&lang=en"),
            "https://www.youtube.com/api/timedtext?v=1&lang=en"
        );
        let json3 = br#"{"events":[{"tStartMs":1000,"dDurationMs":2000,"segs":[{"utf8":"Hi"}]}]}"#;
        assert!(is_json3_caption_bytes(json3));
        assert_eq!(
            parse_youtube_caption_bytes(json3)
                .as_ref()
                .map(|p| p.lines.len()),
            Some(1)
        );
        let bom_json3 =
            b"\xEF\xBB\xBF {\"events\":[{\"tStartMs\":1000,\"dDurationMs\":2000,\"segs\":[{\"utf8\":\"Bom\"}]}]}";
        assert!(is_json3_caption_bytes(bom_json3));
        let bom_parsed = parse_youtube_caption_bytes(bom_json3);
        assert_eq!(bom_parsed.as_ref().map(|p| p.text.as_str()), Some("Bom"));
        assert!(!is_json3_caption_bytes(
            b"<transcript><text start=\"1\">hi</text></transcript>"
        ));
    }

    #[test]
    fn excluding_providers_skips_them_and_changes_cache_key() {
        let mut req = LyricsFetchRequestJson {
            title: "Song".to_owned(),
            artist: "Artist".to_owned(),
            album: String::new(),
            duration_seconds: 240,
            provider_order: String::new(),
            spotify_track_id: String::new(),
            youtube_video_id: String::new(),
            find_word_timing: true,
            exclude_providers: String::new(),
        };
        let host = LyricsSessionHost::new(0, 4);
        assert_eq!(host.active_provider_order(&req).len(), 19);
        let full_key = build_cache_key(&req);
        req.exclude_providers = "LRCLIB, binilyrics".to_owned();
        let order = host.active_provider_order(&req);
        assert!(!order.contains(&(LyricsProvider::Lrclib as u8)));
        assert!(!order.contains(&(LyricsProvider::BiniLyrics as u8)));
        assert_eq!(order.len(), 17);
        assert_ne!(full_key, build_cache_key(&req));
    }

    fn fetch_req(title: &str, artist: &str, album: &str, duration: i64) -> LyricsFetchRequestJson {
        LyricsFetchRequestJson {
            title: title.to_owned(),
            artist: artist.to_owned(),
            album: album.to_owned(),
            duration_seconds: duration,
            provider_order: String::new(),
            spotify_track_id: String::new(),
            youtube_video_id: String::new(),
            find_word_timing: true,
            exclude_providers: String::new(),
        }
    }

    #[test]
    fn disk_cache_round_trips_and_separates_album_versions() {
        let dir = std::env::temp_dir().join(format!(
            "vnotch-lyrics-disk-cache-test-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let req_a = fetch_req("Song", "Artist", "Album A", 300);
        let key_a = build_cache_key(&req_a);
        let entry = LyricsCacheEntry {
            provider: "LRCLIB".to_owned(),
            lyrics: parse_lyrics(b"[05:00.00]hello", false, LyricFormatKind::Lrc).unwrap(),
        };
        assert!(disk_cache_write_at(&dir, &key_a, &entry));
        let loaded = disk_cache_read_at(&dir, &key_a).expect("saved entry loads");
        assert_eq!(loaded.provider, "LRCLIB");
        assert_eq!(loaded.lyrics.text, "hello");

        let key_b = build_cache_key(&fetch_req("Song", "Artist", "Album B", 300));
        assert_ne!(disk_cache_hash(&key_a), disk_cache_hash(&key_b));
        assert!(disk_cache_read_at(&dir, &key_b).is_none());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn saved_record_wins_unless_fresh_record_ranks_higher() {
        let key = build_cache_key(&fetch_req("Song", "Artist", "", 300));
        let saved = LyricsCacheEntry {
            provider: "LRCLIB".to_owned(),
            lyrics: parse_lyrics(b"[05:00.00]end here", false, LyricFormatKind::Lrc).unwrap(),
        };
        let worse = LyricsCacheEntry {
            provider: "BiniLyrics".to_owned(),
            lyrics: parse_lyrics(b"[03:00.00]short", false, LyricFormatKind::Lrc).unwrap(),
        };
        let better = LyricsCacheEntry {
            provider: "BetterLyrics".to_owned(),
            lyrics: parse_lyrics(
                b"[05:00.00]<05:00.00>end <05:00.20>here",
                false,
                LyricFormatKind::Lrc,
            )
            .unwrap(),
        };
        let keep = pick_winner_with_saved(&key, Some(saved.clone()), Some(worse)).unwrap();
        assert_eq!(keep.provider, "LRCLIB");
        let keep_on_miss = pick_winner_with_saved(&key, Some(saved.clone()), None).unwrap();
        assert_eq!(keep_on_miss.provider, "LRCLIB");
        let upgrade = pick_winner_with_saved(&key, Some(saved), Some(better)).unwrap();
        assert_eq!(upgrade.provider, "BetterLyrics");
    }

    #[test]
    fn provider_cooldown_backs_off_and_resets_after_success() {
        assert_eq!(cooldown_for_failures(1), Duration::from_secs(120));
        assert_eq!(cooldown_for_failures(2), Duration::from_secs(240));
        assert_eq!(cooldown_for_failures(3), Duration::from_secs(480));
        assert_eq!(cooldown_for_failures(8), Duration::from_secs(1800));

        let host = LyricsSessionHost::new(0, 4);
        host.mark_cooldown(1);
        host.mark_cooldown(1);
        let failures = host
            .provider_health
            .lock()
            .get(&1)
            .map(|health| health.consecutive_failures);
        assert_eq!(failures, Some(2));
        assert!(host.is_in_cooldown(1));
        host.record_provider_success(1);
        assert!(!host.is_in_cooldown(1));
        let failures_after = host
            .provider_health
            .lock()
            .get(&1)
            .map(|health| health.consecutive_failures);
        assert_eq!(failures_after, Some(0));
    }

    #[test]
    fn coalesces_concurrent_forced_subtitle_fetches() {
        let host = LyricsSessionHost::new(0, 16);
        assert!(!host.try_serve_or_coalesce_subtitles(("v1|en|true", "v1"), 1, true));
        assert!(host.try_serve_or_coalesce_subtitles(("v1|en|true", "v1"), 2, true));
        let waiters = host.sub_in_flight.lock().remove("v1|en|true");
        assert_eq!(waiters, Some(vec![1, 2]));
    }
}
