//! Async HTTP upstream clients for all 17 synced and fallback lyrics providers.

use std::net::IpAddr;
use std::sync::Arc;
use std::time::Duration;

use reqwest::{Client, StatusCode, Url};
use tokio::sync::OnceCell;
use vnotch_core::foundation::catalog::{CatalogKind, CatalogQuery, catalog_select};
use vnotch_core::foundation::catalog_match::{
    lyrics_header_has_edition_mismatch, lyrics_normalize_for_matching,
};
use vnotch_core::lyrics::{
    LyricFormatKind, LyricsLookupMeta, LyricsProvider, LyricsSyncTier, MusixmatchMacroResult,
    ParsedLyrics, ProviderPayloadResult, classify_sync_tier, decode_html_entities,
    decode_krc_to_utf8,
    extract_genius_lyrics_html, extract_genius_song_url, extract_megalobiz_href,
    extract_megalobiz_lrc, extract_ytm_lyrics_browse_id, extract_ytm_search_video_id,
    generate_search_candidates, lyrics_candidate_matches, lyrics_payload_matches, parse_lyrics,
    parse_musixmatch_macro_payload, parse_musixmatch_richsync_envelope, parse_simpmusic_payload,
    parse_lrclib_lyricsfile, parse_structured_lyrics_payload, parse_ytm_browse_lyrics,
    select_catalog_track_id, strip_title_extras,
};
use vnotch_core::media::youtube::{YoutubeParseKind, parse_youtube_payload};

use super::http_shared::{MAX_TEXT_RESPONSE_BYTES, decode_base64, http_client, read_limited_bytes};
use super::lyrics_providers::{
    LyricsCacheEntry, LyricsFetchRequestJson, LyricsSessionHost, SubtitleConfigJson,
    fetch_youtube_subtitles,
};

const TIMEOUT_FAST: Duration = Duration::from_millis(2200);
const TIMEOUT_SCRAPE: Duration = Duration::from_millis(2700);
const BROWSER_UA: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

pub(crate) struct ProviderHit {
    pub(crate) tier: LyricsSyncTier,
    pub(crate) entry: LyricsCacheEntry,
}

pub(crate) enum ProviderOutcome {
    Hit(ProviderHit),
    Miss,
    Cooldown,
}

/// Per-request shared context coalescing common ID lookups (`YouTube` `videoId`) across parallel tasks.
pub(crate) struct SharedLookupContext {
    pub(crate) host: Arc<LyricsSessionHost>,
    pub(crate) req: LyricsFetchRequestJson,
    pub(crate) spotify_id: String,
    pub(crate) subtitle_cfg: SubtitleConfigJson,
    yt_video_id: OnceCell<Option<String>>,
}

impl SharedLookupContext {
    pub(crate) fn new(
        host: Arc<LyricsSessionHost>,
        req: LyricsFetchRequestJson,
        spotify_id: String,
        subtitle_cfg: SubtitleConfigJson,
    ) -> Self {
        Self {
            host,
            req,
            spotify_id,
            subtitle_cfg,
            yt_video_id: OnceCell::new(),
        }
    }

    pub(crate) fn meta(&self) -> LyricsLookupMeta<'_> {
        lookup_meta(&self.req)
    }

    pub(crate) async fn resolve_yt_video_id(&self, client: &Client) -> Option<String> {
        let explicit = self.req.youtube_video_id.trim();
        if !explicit.is_empty() {
            return Some(explicit.to_owned());
        }
        self.yt_video_id
            .get_or_init(|| search_ytm_video_id(client, &self.req))
            .await
            .clone()
    }
}

pub(crate) async fn try_fetch_from_provider(
    provider_idx: u8,
    ctx: &SharedLookupContext,
) -> ProviderOutcome {
    let Ok(client) = http_client() else {
        return ProviderOutcome::Miss;
    };
    let Some(provider) = LyricsProvider::from_index(provider_idx) else {
        return ProviderOutcome::Miss;
    };
    dispatch_provider(provider, client, ctx).await
}

async fn dispatch_provider(
    provider: LyricsProvider,
    client: &Client,
    ctx: &SharedLookupContext,
) -> ProviderOutcome {
    match provider {
        LyricsProvider::BiniLyrics => fetch_binilyrics(client, &ctx.req).await,
        LyricsProvider::BetterLyrics | LyricsProvider::BetterLyricsPortato => {
            fetch_betterlyrics_variant(provider, client, ctx).await
        }
        LyricsProvider::PaxSenix => fetch_paxsenix_apple(client, ctx).await,
        LyricsProvider::PaxSenixSpotify => fetch_paxsenix_spotify(client, ctx).await,
        LyricsProvider::PaxSenixMusixmatch => fetch_paxsenix_musixmatch(client, &ctx.req).await,
        LyricsProvider::LyricsPlus => fetch_lyricsplus(client, &ctx.req).await,
        LyricsProvider::SimpMusic => fetch_simpmusic(client, ctx).await,
        LyricsProvider::Unison => fetch_unison(client, ctx).await,
        LyricsProvider::YouTubeCaptions => fetch_yt_captions_provider(client, ctx).await,
        LyricsProvider::YouTubeMusic => fetch_yt_music_provider(client, ctx).await,
        LyricsProvider::Megalobiz => fetch_megalobiz(client, ctx).await,
        LyricsProvider::KuGou => fetch_kugou(client, &ctx.req).await,
        LyricsProvider::NetEase => fetch_netease(client, ctx).await,
        LyricsProvider::QqMusic => fetch_qq_music(client, ctx).await,
        LyricsProvider::Lrclib => fetch_lrclib_candidates(client, &ctx.req).await,
        LyricsProvider::Musixmatch => fetch_musixmatch_direct(client, ctx).await,
        LyricsProvider::Genius => fetch_genius(client, ctx).await,
        LyricsProvider::Qobuzify => fetch_qobuzify(client, ctx).await,
    }
}

const BETTERLYRICS_PRIMARY: &str = "https://lyrics-api.boidu.dev/getLyrics";
const BETTERLYRICS_MIRROR: &str = "https://api.betterlyrics.org/getLyrics";
const BETTERLYRICS_PORTATO: &str = "https://lyrics-api.boidu.dev/qq/getLyrics";
const BETTERLYRICS_KUGOU: &str = "https://lyrics-api.boidu.dev/kugou/getLyrics";
const BINILYRICS_BASES: [&str; 2] = ["https://lyrics-api.binimum.org/", "https://lrc.red/api/v1"];
const NETEASE_SEARCH: &str = "https://music.163.com/api/search/get/web";
const NETEASE_LYRIC: &str = "https://music.163.com/api/song/lyric";
const NETEASE_REFERER: &str = "https://music.163.com/";
const QQ_SEARCH: &str = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp";
const QQ_LYRIC: &str = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg";
const QQ_REFERER: &str = "https://y.qq.com/portal/player.html";

async fn fetch_betterlyrics_variant(
    provider: LyricsProvider,
    client: &Client,
    ctx: &SharedLookupContext,
) -> ProviderOutcome {
    if matches!(provider, LyricsProvider::BetterLyricsPortato) {
        let primary = fetch_betterlyrics_endpoint(
            client,
            ctx,
            BETTERLYRICS_PORTATO,
            "BetterLyrics Portato",
            true,
        )
        .await;
        if matches!(primary, ProviderOutcome::Hit(_)) {
            return primary;
        }
        // The QQ endpoint often needs a key on cache misses. The KuGou endpoint
        // serves some of the same cached songs without a key.
        let fallback = fetch_betterlyrics_endpoint(
            client,
            ctx,
            BETTERLYRICS_KUGOU,
            "BetterLyrics Portato",
            false,
        )
        .await;
        return combine_provider_outcomes(primary, fallback);
    }
    let primary = fetch_betterlyrics_endpoint(
        client,
        ctx,
        BETTERLYRICS_PRIMARY,
        "BetterLyrics",
        true,
    )
    .await;
    if matches!(primary, ProviderOutcome::Hit(_)) || matches!(primary, ProviderOutcome::Miss) {
        return primary;
    }
    let fallback = fetch_betterlyrics_endpoint(
        client,
        ctx,
        BETTERLYRICS_MIRROR,
        "BetterLyrics",
        true,
    )
    .await;
    combine_provider_outcomes(primary, fallback)
}

/// Combines a primary outcome with a fallback host result. A healthy miss on either
/// host counts as a healthy provider so one dead mirror does not cool down the name.
fn combine_provider_outcomes(primary: ProviderOutcome, fallback: ProviderOutcome) -> ProviderOutcome {
    match (&primary, &fallback) {
        (_, ProviderOutcome::Hit(_)) => fallback,
        (ProviderOutcome::Hit(_), _) | (ProviderOutcome::Miss, _) => primary,
        (ProviderOutcome::Cooldown, ProviderOutcome::Cooldown) => ProviderOutcome::Cooldown,
        (ProviderOutcome::Cooldown, ProviderOutcome::Miss) => fallback,
    }
}

fn should_cooldown_status(status: StatusCode) -> bool {
    status.is_server_error() || status == StatusCode::TOO_MANY_REQUESTS
}

fn is_safe_public_https(url: &Url) -> bool {
    if url.scheme() != "https" {
        return false;
    }
    let Some(host) = url.host_str() else {
        return false;
    };
    if host.eq_ignore_ascii_case("localhost") || !host.contains('.') {
        return false;
    }
    if let Ok(ip) = host.trim_matches(['[', ']']).parse::<IpAddr>() {
        return match ip {
            IpAddr::V4(v4) => !v4.is_private() && !v4.is_loopback() && !v4.is_link_local(),
            IpAddr::V6(v6) => !v6.is_loopback() && !v6.is_unspecified(),
        };
    }
    true
}

async fn get_https_bytes(
    client: &Client,
    url: Url,
    ua: Option<&str>,
    timeout: Duration,
) -> Result<Option<Vec<u8>>, ()> {
    get_https_bytes_with_headers(client, url, ua, &[], timeout).await
}

async fn get_https_bytes_with_headers(
    client: &Client,
    mut url: Url,
    ua: Option<&str>,
    headers: &[(&str, &str)],
    timeout: Duration,
) -> Result<Option<Vec<u8>>, ()> {
    for _ in 0..=3 {
        if !is_safe_public_https(&url) {
            return Ok(None);
        }
        let mut req = client.get(url.clone());
        if let Some(agent) = ua {
            req = req.header("User-Agent", agent);
        }
        for (name, value) in headers {
            req = req.header(*name, *value);
        }
        let Ok(resp) = req.timeout(timeout).send().await else {
            return Err(());
        };
        if should_cooldown_status(resp.status()) {
            return Err(());
        }
        if resp.status().is_redirection() {
            let Some(next) = resolve_redirect_target(&url, &resp) else {
                return Ok(None);
            };
            url = next;
            continue;
        }
        if !resp.status().is_success() {
            return Ok(None);
        }
        return Ok(read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES).await);
    }
    Ok(None)
}

fn resolve_redirect_target(base: &Url, resp: &reqwest::Response) -> Option<Url> {
    let loc = resp.headers().get("location")?.to_str().ok()?;
    base.join(loc).ok()
}

fn wrap_payload_outcome(provider: &str, payload: ProviderPayloadResult) -> ProviderOutcome {
    match payload {
        ProviderPayloadResult::Parsed(tier, lyrics) if !lyrics.lines.is_empty() => {
            ProviderOutcome::Hit(ProviderHit {
                tier,
                entry: LyricsCacheEntry {
                    provider: provider.to_owned(),
                    lyrics,
                },
            })
        }
        _ => ProviderOutcome::Miss,
    }
}

fn wrap_matched_payload(
    provider: &str,
    bytes: &[u8],
    meta: LyricsLookupMeta<'_>,
) -> ProviderOutcome {
    if !lyrics_payload_matches(bytes, meta) {
        return ProviderOutcome::Miss;
    }
    wrap_payload_outcome(provider, parse_structured_lyrics_payload(bytes))
}

fn wrap_parsed_lyrics(provider: &str, parsed: ParsedLyrics, plain: bool) -> ProviderOutcome {
    let Some(tier) = classify_sync_tier(&parsed, plain) else {
        return ProviderOutcome::Miss;
    };
    ProviderOutcome::Hit(ProviderHit {
        tier,
        entry: LyricsCacheEntry {
            provider: provider.to_owned(),
            lyrics: parsed,
        },
    })
}

async fn resolve_structured_or_redirect(
    client: &Client,
    provider: &str,
    bytes: &[u8],
    meta: Option<LyricsLookupMeta<'_>>,
) -> ProviderOutcome {
    // Raw lyrics are trusted only after an exact catalog/track-ID lookup.
    if meta.is_some_and(|meta| !lyrics_payload_matches(bytes, meta)) {
        return ProviderOutcome::Miss;
    }
    match parse_structured_lyrics_payload(bytes) {
        ProviderPayloadResult::RedirectUrl(next) => {
            let Ok(url) = Url::parse(&next) else {
                return ProviderOutcome::Miss;
            };
            let Ok(Some(ttml)) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
                return ProviderOutcome::Miss;
            };
            wrap_payload_outcome(provider, parse_structured_lyrics_payload(&ttml))
        }
        other => wrap_payload_outcome(provider, other),
    }
}

fn binilyrics_lookup_attempts(req: &LyricsFetchRequestJson) -> Vec<(String, String, String)> {
    let title = strip_title_extras(&req.title, false);
    let artist = req.artist.trim();
    let album = req.album.trim();
    let primary = primary_artist_for_lookup(artist);
    let mut attempts = vec![(title.clone(), artist.to_owned(), album.to_owned())];
    let fallback_artist = if primary == artist { artist } else { primary };
    let needs_fallback = (!album.is_empty() || fallback_artist != artist)
        && !fallback_artist.is_empty();
    if needs_fallback {
        attempts.push((title, fallback_artist.to_owned(), String::new()));
    }
    attempts
}

async fn fetch_binilyrics(client: &Client, req: &LyricsFetchRequestJson) -> ProviderOutcome {
    let dur = req.duration_seconds.max(0).to_string();
    let attempts = binilyrics_lookup_attempts(req);
    let mut saw_healthy_response = false;
    let mut saw_transport_error = false;
    'base: for base in BINILYRICS_BASES {
        for (title, artist, album) in &attempts {
            let Ok(url) = Url::parse_with_params(
                base,
                &[
                    ("track", title.as_str()),
                    ("artist", artist.as_str()),
                    ("album", album.as_str()),
                    ("duration", dur.as_str()),
                ],
            ) else {
                continue;
            };
            let maybe = match get_https_bytes(client, url, None, TIMEOUT_FAST).await {
                Ok(bytes) => {
                    saw_healthy_response = true;
                    bytes
                }
                Err(()) => {
                    saw_transport_error = true;
                    continue 'base;
                }
            };
            let Some(bytes) = maybe else {
                continue;
            };
            let root = serde_json::from_slice::<serde_json::Value>(&bytes).ok();
            if let Some(results) = root
                .as_ref()
                .and_then(|v| v.get("results"))
                .and_then(serde_json::Value::as_array)
            {
                let Some(target) = choose_binilyrics_url(results, lookup_meta(req)) else {
                    continue;
                };
                let Ok(target_url) = Url::parse(&target) else {
                    continue;
                };
                let Ok(Some(ttml)) = get_https_bytes(client, target_url, None, TIMEOUT_FAST).await
                else {
                    saw_transport_error = true;
                    continue 'base;
                };
                return wrap_payload_outcome("BiniLyrics", parse_structured_lyrics_payload(&ttml));
            }
            return resolve_structured_or_redirect(client, "BiniLyrics", &bytes, None).await;
        }
    }
    if saw_transport_error && !saw_healthy_response {
        ProviderOutcome::Cooldown
    } else {
        ProviderOutcome::Miss
    }
}

fn choose_binilyrics_url(
    results: &[serde_json::Value],
    meta: LyricsLookupMeta<'_>,
) -> Option<String> {
    let mut best: Option<(i32, i64, String)> = None;
    for item in results {
        if !lyrics_candidate_matches(item, meta) {
            continue;
        }
        let timing = item
            .get("timing_type")
            .and_then(serde_json::Value::as_str)
            .unwrap_or("");
        let tier = if timing.eq_ignore_ascii_case("word") || timing.eq_ignore_ascii_case("syllable") {
            2
        } else if timing.eq_ignore_ascii_case("line") {
            1
        } else {
            continue;
        };
        let Some(url) = item
            .get("lyricsUrl")
            .and_then(serde_json::Value::as_str)
            .map(str::trim)
            .filter(|u| u.starts_with("https://"))
        else {
            continue;
        };
        let cand_secs = item
            .get("duration")
            .and_then(serde_json::Value::as_f64)
            .unwrap_or(0.0);
        #[allow(
            clippy::cast_possible_truncation,
            clippy::cast_precision_loss,
            reason = "Duration diff in seconds fits in f64/i64"
        )]
        let diff = if meta.duration_secs > 0 && cand_secs > 0.0 {
            (cand_secs - (meta.duration_secs as f64)).abs() as i64
        } else {
            0
        };
        // BiniLyrics timing belongs to the listed release duration. A record
        // whose duration differs by more than a few seconds is a different cut
        // (for example a version with a shorter intro) and would drift out of
        // sync; let the other providers race for a closer record instead.
        if meta.duration_secs > 0 && cand_secs > 0.0 && diff > 6 {
            continue;
        }
        let better = best.as_ref().is_none_or(|(best_tier, best_diff, _)| {
            tier > *best_tier || (tier == *best_tier && diff < *best_diff)
        });
        if better {
            best = Some((tier, diff, url.to_owned()));
        }
    }
    best.map(|(_, _, url)| url)
}

async fn fetch_betterlyrics_endpoint(
    client: &Client,
    ctx: &SharedLookupContext,
    endpoint: &str,
    name: &str,
    include_album_and_video: bool,
) -> ProviderOutcome {
    let dur = ctx.req.duration_seconds.max(0).to_string();
    let title = strip_title_extras(&ctx.req.title, false);
    let mut params = vec![
        ("s", title.as_str()),
        ("a", ctx.req.artist.trim()),
        ("d", dur.as_str()),
    ];
    if include_album_and_video {
        params.push(("al", ctx.req.album.trim()));
        let vid = ctx.req.youtube_video_id.trim();
        if !vid.is_empty() {
            params.push(("v", vid));
        }
    }
    let Ok(url) = Url::parse_with_params(endpoint, &params) else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
        return ProviderOutcome::Cooldown;
    };
    let Some(b) = maybe else {
        return ProviderOutcome::Miss;
    };
    match parse_structured_lyrics_payload(&b) {
        ProviderPayloadResult::RedirectUrl(next) => {
            let Ok(next_url) = Url::parse(&next) else {
                return ProviderOutcome::Miss;
            };
            let Ok(Some(ttml)) = get_https_bytes(client, next_url, None, TIMEOUT_FAST).await else {
                return ProviderOutcome::Miss;
            };
            wrap_payload_outcome(name, parse_structured_lyrics_payload(&ttml))
        }
        other => wrap_payload_outcome(name, other),
    }
}

const MAX_UNCOVERED_SECS: i64 = 50;

fn primary_artist_for_lookup(artist: &str) -> &str {
    let trimmed = artist.trim();
    if trimmed.is_empty() {
        return trimmed;
    }
    let lower = trimmed.to_ascii_lowercase();
    let mut end = trimmed.len();
    for sep in [",", ";", " featuring ", " feat. ", " feat ", " ft. ", " ft "] {
        if let Some(pos) = lower.find(sep)
            && pos > 0
            && pos < end
        {
            end = pos;
        }
    }
    let primary = trimmed[..end].trim();
    if primary.is_empty() { trimmed } else { primary }
}

fn lyrics_end_secs(lyrics: &ParsedLyrics) -> f64 {
    let last_line_end = lyrics.lines.last().map_or(0, |line| {
        let words = lyrics.line_words(line);
        words
            .last()
            .map_or(line.start_ticks, |word| line.start_ticks.max(word.end_ticks))
    });
    let last_word_end = lyrics.words.last().map_or(0, |word| word.end_ticks);
    last_line_end.max(last_word_end).max(0) as f64 / 10_000_000.0
}

fn lyrics_span_covers_duration(lyrics: &ParsedLyrics, duration_secs: i64) -> bool {
    if duration_secs <= 0 {
        return true;
    }
    let end_secs = lyrics_end_secs(lyrics);
    if end_secs <= 0.0 {
        return true;
    }
    let duration = duration_secs as f64;
    let uncovered = duration - end_secs;
    !(uncovered > MAX_UNCOVERED_SECS as f64 && uncovered * 5.0 > duration)
}

fn qobuzify_parse_and_validate(
    bytes: &[u8],
    meta: LyricsLookupMeta<'_>,
    verify_identity: bool,
) -> ProviderOutcome {
    if verify_identity && !lyrics_payload_matches(bytes, meta) {
        return ProviderOutcome::Miss;
    }
    let ProviderPayloadResult::Parsed(tier, lyrics) = parse_structured_lyrics_payload(bytes) else {
        return ProviderOutcome::Miss;
    };
    if lyrics.lines.is_empty() || !lyrics_span_covers_duration(&lyrics, meta.duration_secs) {
        return ProviderOutcome::Miss;
    }
    ProviderOutcome::Hit(ProviderHit {
        tier,
        entry: LyricsCacheEntry {
            provider: "Qobuzify".to_owned(),
            lyrics,
        },
    })
}

async fn fetch_qobuzify(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let title = strip_title_extras(&ctx.req.title, false);
    if !ctx.spotify_id.is_empty() {
        let Ok(url) = Url::parse_with_params(
            "https://api.qobuzify.app/v2/track",
            &[("spotifyId", ctx.spotify_id.as_str())],
        ) else {
            return ProviderOutcome::Miss;
        };
        let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
            return ProviderOutcome::Cooldown;
        };
        let Some(bytes) = maybe else {
            return ProviderOutcome::Miss;
        };
        return qobuzify_parse_and_validate(&bytes, ctx.meta(), false);
    }

    let full_artist = ctx.req.artist.trim();
    let primary_artist = primary_artist_for_lookup(full_artist);
    let mut artists: Vec<&str> = Vec::new();
    if !primary_artist.is_empty() {
        artists.push(primary_artist);
    }
    if !full_artist.is_empty() && !full_artist.eq_ignore_ascii_case(primary_artist) {
        artists.push(full_artist);
    }
    if artists.is_empty() {
        artists.push(full_artist);
    }

    for artist in artists {
        let Ok(url) = Url::parse_with_params(
            "https://api.qobuzify.app/v2/track",
            &[("name", title.as_str()), ("artist", artist)],
        ) else {
            continue;
        };
        let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
            return ProviderOutcome::Cooldown;
        };
        let Some(bytes) = maybe else {
            continue;
        };
        let meta = LyricsLookupMeta {
            title: ctx.req.title.trim(),
            artist,
            duration_secs: ctx.req.duration_seconds,
        };
        let out = qobuzify_parse_and_validate(&bytes, meta, true);
        if matches!(out, ProviderOutcome::Hit(_)) {
            return out;
        }
    }
    ProviderOutcome::Miss
}

async fn fetch_paxsenix_apple(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let Some(apple_id) = resolve_apple_track_id(client, ctx).await else {
        return ProviderOutcome::Miss;
    };
    for ttml_flag in ["true", "false"] {
        let Ok(url) = Url::parse_with_params(
            "https://lyrics.paxsenix.org/apple-music/lyrics",
            &[("id", apple_id.as_str()), ("ttml", ttml_flag), ("v", "2")],
        ) else {
            continue;
        };
        let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
            return ProviderOutcome::Cooldown;
        };
        if let Some(bytes) = maybe {
            let out = resolve_structured_or_redirect(client, "PaxSenix", &bytes, None).await;
            if !matches!(out, ProviderOutcome::Miss) {
                return out;
            }
        }
    }
    ProviderOutcome::Miss
}

async fn resolve_apple_track_id(client: &Client, ctx: &SharedLookupContext) -> Option<String> {
    let q = clean_query(&ctx.req.title, &ctx.req.artist, " ");
    if let Ok(url) = Url::parse_with_params(
        "https://lyrics.paxsenix.org/apple-music/search",
        &[("q", q.as_str())],
    ) && let Ok(Some(bytes)) = get_https_bytes(client, url, None, TIMEOUT_FAST).await
        && let Some(id) = select_catalog_track_id(&bytes, ctx.meta())
    {
        return Some(id);
    }
    let url = Url::parse_with_params(
        "https://itunes.apple.com/search",
        &[("term", q.as_str()), ("entity", "song"), ("limit", "5")],
    )
    .ok()?;
    let bytes = get_https_bytes(client, url, None, TIMEOUT_FAST)
        .await
        .ok()??;
    select_catalog_track_id(&bytes, ctx.meta())
}

async fn fetch_paxsenix_spotify(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let sid = resolve_paxsenix_spotify_id(client, ctx).await;
    let dur = ctx.req.duration_seconds.max(0).to_string();
    let title = strip_title_extras(&ctx.req.title, false);
    let url = if sid.is_empty() {
        Url::parse_with_params(
            "https://lyrics.paxsenix.org/spotify/lyrics",
            &[
                ("t", title.as_str()),
                ("a", ctx.req.artist.trim()),
                ("d", dur.as_str()),
            ],
        )
    } else {
        Url::parse_with_params(
            "https://lyrics.paxsenix.org/spotify/lyrics",
            &[("id", sid.as_str())],
        )
    };
    let Ok(parsed_url) = url else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe) = get_https_bytes(client, parsed_url, None, TIMEOUT_FAST).await else {
        return ProviderOutcome::Cooldown;
    };
    maybe.map_or(ProviderOutcome::Miss, |b| {
        if sid.is_empty() {
            wrap_matched_payload("PaxSenix: Spotify", &b, ctx.meta())
        } else {
            wrap_payload_outcome("PaxSenix: Spotify", parse_structured_lyrics_payload(&b))
        }
    })
}

async fn resolve_paxsenix_spotify_id(client: &Client, ctx: &SharedLookupContext) -> String {
    let mut sid = ctx.spotify_id.clone();
    if sid.is_empty() {
        let q = clean_query(&ctx.req.title, &ctx.req.artist, " ");
        if let Ok(s_url) = Url::parse_with_params(
            "https://lyrics.paxsenix.org/spotify/search",
            &[("q", q.as_str())],
        ) && let Ok(Some(sb)) = get_https_bytes(client, s_url, None, TIMEOUT_FAST).await
        {
            sid = select_catalog_track_id(&sb, ctx.meta()).unwrap_or_default();
        }
    }
    sid
}

async fn fetch_paxsenix_musixmatch(
    client: &Client,
    req: &LyricsFetchRequestJson,
) -> ProviderOutcome {
    let dur = req.duration_seconds.max(0).to_string();
    let title = strip_title_extras(&req.title, false);
    for mode in ["word", "line"] {
        let Ok(url) = Url::parse_with_params(
            "https://lyrics.paxsenix.org/musixmatch/lyrics",
            &[
                ("t", title.as_str()),
                ("a", req.artist.trim()),
                ("d", dur.as_str()),
                ("type", mode),
            ],
        ) else {
            continue;
        };
        let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
            return ProviderOutcome::Cooldown;
        };
        if let Some(b) = maybe {
            let out = wrap_matched_payload("PaxSenix: Musixmatch", &b, lookup_meta(req));
            if !matches!(out, ProviderOutcome::Miss) {
                return out;
            }
        }
    }
    ProviderOutcome::Miss
}

const LYRICSPLUS_MIRRORS: [&str; 2] = [
    "https://lyricsplus.prjktla.workers.dev/v2/lyrics/get",
    "https://lyrics-plus-backend.vercel.app/v2/lyrics/get",
];

async fn fetch_lyricsplus(client: &Client, req: &LyricsFetchRequestJson) -> ProviderOutcome {
    let dur = req.duration_seconds.max(0).to_string();
    let title = strip_title_extras(&req.title, false);
    let mut all_err = true;
    for base in LYRICSPLUS_MIRRORS {
        let Ok(url) = Url::parse_with_params(
            base,
            &[
                ("title", title.as_str()),
                ("artist", req.artist.trim()),
                ("album", req.album.trim()),
                ("duration", dur.as_str()),
            ],
        ) else {
            continue;
        };
        if let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await {
            all_err = false;
            if let Some(b) = maybe {
                let out = wrap_matched_payload("LyricsPlus", &b, lookup_meta(req));
                if !matches!(out, ProviderOutcome::Miss) {
                    return out;
                }
            }
        }
    }
    if all_err {
        ProviderOutcome::Cooldown
    } else {
        ProviderOutcome::Miss
    }
}

async fn fetch_simpmusic(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    if let Some(vid) = ctx.resolve_yt_video_id(client).await
        && let Ok(url) = Url::parse(&format!("https://api-lyrics.simpmusic.org/v1/{vid}"))
        && let Ok(Some(b)) = get_https_bytes(client, url, None, TIMEOUT_FAST).await
    {
        let out = wrap_payload_outcome("SimpMusic", parse_simpmusic_payload(&b, ctx.meta()));
        if !matches!(out, ProviderOutcome::Miss) {
            return out;
        }
    }
    let q = clean_query(&ctx.req.title, &ctx.req.artist, " ");
    let Ok(url) = Url::parse_with_params(
        "https://api-lyrics.simpmusic.org/v1/search",
        &[("q", q.as_str())],
    ) else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
        return ProviderOutcome::Cooldown;
    };
    maybe.map_or(ProviderOutcome::Miss, |b| {
        wrap_payload_outcome("SimpMusic", parse_simpmusic_payload(&b, ctx.meta()))
    })
}

async fn fetch_unison(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let title = strip_title_extras(&ctx.req.title, false);
    let vid = ctx.resolve_yt_video_id(client).await.unwrap_or_default();
    for base in [
        "https://unison.boidu.dev/lyrics",
        "https://unison.betterlyrics.org/lyrics",
    ] {
        let mut params = vec![("s", title.as_str()), ("a", ctx.req.artist.trim())];
        if !vid.is_empty() {
            params.push(("v", vid.as_str()));
        }
        let Ok(url) = Url::parse_with_params(base, &params) else {
            continue;
        };
        if let Ok(Some(b)) = get_https_bytes(client, url, None, TIMEOUT_FAST).await {
            let out = resolve_structured_or_redirect(client, "Unison", &b, Some(ctx.meta())).await;
            if !matches!(out, ProviderOutcome::Miss) {
                return out;
            }
        }
    }
    ProviderOutcome::Miss
}

async fn fetch_yt_captions_provider(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let Some(vid) = ctx.resolve_yt_video_id(client).await else {
        return ProviderOutcome::Miss;
    };
    let Some((_, _, Some(parsed))) = fetch_youtube_subtitles(&vid, &ctx.subtitle_cfg).await else {
        return ProviderOutcome::Miss;
    };
    wrap_parsed_lyrics("YouTube captions", parsed, false)
}

async fn fetch_yt_music_provider(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let Some(vid) = ctx.resolve_yt_video_id(client).await else {
        return ProviderOutcome::Miss;
    };
    let Some(browse_id) = resolve_ytm_lyrics_browse_id(client, &vid).await else {
        return ProviderOutcome::Miss;
    };
    let browse_body = serde_json::json!({
        "browseId": browse_id,
        "context": ytm_web_remix_context()
    });
    let Some(browse_bytes) = post_ytm_json(
        client,
        "https://music.youtube.com/youtubei/v1/browse",
        &browse_body,
    )
    .await
    else {
        return ProviderOutcome::Miss;
    };
    wrap_payload_outcome(
        "YouTube Music",
        parse_ytm_browse_lyrics(&browse_bytes, ctx.req.duration_seconds),
    )
}

async fn resolve_ytm_lyrics_browse_id(client: &Client, vid: &str) -> Option<String> {
    let next_body = serde_json::json!({
        "videoId": vid,
        "context": ytm_web_remix_context()
    });
    let next_bytes = post_ytm_json(
        client,
        "https://music.youtube.com/youtubei/v1/next",
        &next_body,
    )
    .await?;
    let browse_id = extract_ytm_lyrics_browse_id(&next_bytes)?;
    Some(browse_id)
}

async fn search_ytm_video_id(client: &Client, req: &LyricsFetchRequestJson) -> Option<String> {
    let q = clean_query(&req.title, &req.artist, " ");
    let body = serde_json::json!({
        "query": q,
        "params": "EgWKAQIIAWoKEAkQBRAKEAMQBA%3D%3D",
        "context": ytm_web_remix_context()
    });
    let bytes = post_ytm_json(
        client,
        "https://music.youtube.com/youtubei/v1/search",
        &body,
    )
    .await?;
    extract_ytm_search_video_id(
        &bytes,
        LyricsLookupMeta {
            title: &req.title,
            artist: &req.artist,
            duration_secs: req.duration_seconds,
        },
    )
}

fn ytm_web_remix_context() -> serde_json::Value {
    serde_json::json!({
        "client": {
            "clientName": "WEB_REMIX",
            "clientVersion": "1.20250310.01.00",
            "hl": "en",
            "gl": "US"
        }
    })
}

async fn post_ytm_json(client: &Client, url: &str, payload: &serde_json::Value) -> Option<Vec<u8>> {
    let resp = client
        .post(url)
        .header("Origin", "https://music.youtube.com")
        .header("Referer", "https://music.youtube.com/")
        .timeout(TIMEOUT_FAST)
        .json(payload)
        .send()
        .await
        .ok()?;
    if !resp.status().is_success() {
        return None;
    }
    read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES).await
}

async fn fetch_megalobiz(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let q = clean_query(&ctx.req.title, &ctx.req.artist, " ");
    let Ok(search_url) = Url::parse_with_params(
        "https://www.megalobiz.com/search/all",
        &[("qry", q.as_str())],
    ) else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe_html) =
        get_https_bytes(client, search_url, Some(BROWSER_UA), TIMEOUT_SCRAPE).await
    else {
        return ProviderOutcome::Cooldown;
    };
    let Some(search_html) = maybe_html.and_then(|b| String::from_utf8(b).ok()) else {
        return ProviderOutcome::Miss;
    };
    let Some(href) = extract_megalobiz_href(&search_html, ctx.meta()) else {
        return ProviderOutcome::Miss;
    };
    let Ok(page_url) = Url::parse(&format!("https://www.megalobiz.com{href}")) else {
        return ProviderOutcome::Miss;
    };
    let Ok(Some(page_bytes)) =
        get_https_bytes(client, page_url, Some(BROWSER_UA), TIMEOUT_SCRAPE).await
    else {
        return ProviderOutcome::Miss;
    };
    let Ok(page_html) = std::str::from_utf8(&page_bytes) else {
        return ProviderOutcome::Miss;
    };
    wrap_payload_outcome("Megalobiz", extract_megalobiz_lrc(page_html))
}

async fn fetch_kugou(client: &Client, req: &LyricsFetchRequestJson) -> ProviderOutcome {
    let kw = clean_query(&req.title, &req.artist, " - ");
    let dur_ms = (req.duration_seconds.max(0) * 1000).to_string();
    let Ok(search_url) = Url::parse_with_params(
        "https://lyrics.kugou.com/search",
        &[
            ("ver", "1"),
            ("man", "yes"),
            ("client", "pc"),
            ("keyword", kw.as_str()),
            ("duration", dur_ms.as_str()),
            ("hash", ""),
        ],
    ) else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe_bytes) = get_https_bytes(client, search_url, None, TIMEOUT_FAST).await else {
        return ProviderOutcome::Cooldown;
    };
    let Some(bytes) = maybe_bytes else {
        return ProviderOutcome::Miss;
    };
    let Some((id, key)) = select_kugou_candidate(&bytes, req) else {
        return ProviderOutcome::Miss;
    };
    fetch_kugou_download(client, &id, &key, req).await
}

fn select_kugou_candidate(bytes: &[u8], req: &LyricsFetchRequestJson) -> Option<(String, String)> {
    let Ok(mut root) = serde_json::from_slice::<serde_json::Value>(bytes) else {
        return None;
    };
    let candidates = root
        .get_mut("candidates")
        .and_then(serde_json::Value::as_array_mut)?;
    candidates.retain(|candidate| lyrics_candidate_matches(candidate, lookup_meta(req)));
    let Ok(bytes) = serde_json::to_vec(&root) else {
        return None;
    };
    let Ok(sel) = catalog_select(&bytes, CatalogKind::KugouKey, &catalog_query(req)) else {
        return None;
    };
    Some((sel.text, sel.key))
}

async fn fetch_kugou_download(
    client: &Client,
    id: &str,
    accesskey: &str,
    req: &LyricsFetchRequestJson,
) -> ProviderOutcome {
    if id.is_empty() || accesskey.is_empty() {
        return ProviderOutcome::Miss;
    }
    for fmt in ["krc", "lrc"] {
        let Ok(dl_url) = Url::parse_with_params(
            "https://lyrics.kugou.com/download",
            &[
                ("ver", "1"),
                ("client", "pc"),
                ("id", id),
                ("accesskey", accesskey),
                ("fmt", fmt),
                ("charset", "utf8"),
            ],
        ) else {
            continue;
        };
        let Ok(maybe) = get_https_bytes(client, dl_url, None, TIMEOUT_FAST).await else {
            return ProviderOutcome::Cooldown;
        };
        if let Some(bytes) = maybe {
            let out = parse_kugou_download_bytes(&bytes, fmt == "krc");
            if let ProviderOutcome::Hit(hit) = &out
                && lyrics_header_has_edition_mismatch(&req.title, &hit.entry.lyrics.text)
            {
                return ProviderOutcome::Miss;
            }
            if !matches!(out, ProviderOutcome::Miss) {
                return out;
            }
        }
    }
    ProviderOutcome::Miss
}

fn parse_kugou_download_bytes(dl_bytes: &[u8], is_krc: bool) -> ProviderOutcome {
    let Ok(dl_str) = std::str::from_utf8(dl_bytes) else {
        return ProviderOutcome::Miss;
    };
    let Ok(parsed_dl) = parse_youtube_payload(YoutubeParseKind::CatalogKugouDownload, dl_str)
    else {
        return ProviderOutcome::Miss;
    };
    let Some(b64) = parsed_dl.rows.first().map(|r| r.fields[0].as_str()) else {
        return ProviderOutcome::Miss;
    };
    let Some(raw) = decode_base64(b64) else {
        return ProviderOutcome::Miss;
    };
    if is_krc {
        let Ok(plain) = decode_krc_to_utf8(&raw, MAX_TEXT_RESPONSE_BYTES) else {
            return ProviderOutcome::Miss;
        };
        let Ok(parsed) = parse_lyrics(plain.as_bytes(), false, LyricFormatKind::KugouKrc) else {
            return ProviderOutcome::Miss;
        };
        wrap_parsed_lyrics("KuGou", parsed, false)
    } else {
        wrap_payload_outcome("KuGou", parse_structured_lyrics_payload(&raw))
    }
}

async fn fetch_netease(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let req = &ctx.req;
    for (title, artist) in provider_search_queries(req) {
        let query = format!("{} {}", title.trim(), artist.trim());
        let Ok(search_url) = Url::parse_with_params(
            NETEASE_SEARCH,
            &[
                ("csrf_token", ""),
                ("s", query.trim()),
                ("type", "1"),
                ("offset", "0"),
                ("total", "true"),
                ("limit", "10"),
            ],
        ) else {
            continue;
        };
        let maybe = match get_https_bytes_with_headers(
            client,
            search_url,
            Some(BROWSER_UA),
            &[("Referer", NETEASE_REFERER)],
            TIMEOUT_FAST,
        )
        .await
        {
            Ok(bytes) => bytes,
            Err(()) => return ProviderOutcome::Cooldown,
        };
        let Some(bytes) = maybe else {
            continue;
        };
        let Ok(sel) = catalog_select(&bytes, CatalogKind::NetEaseId, &catalog_query(req)) else {
            continue;
        };
        if sel.id <= 0 {
            continue;
        }
        let id = sel.id.to_string();
        let Ok(lyric_url) = Url::parse_with_params(
            NETEASE_LYRIC,
            &[
                ("id", id.as_str()),
                ("lv", "1"),
                ("tv", "1"),
                ("yv", "1"),
                ("lrc", "1"),
                ("kv", "1"),
                ("rv", "1"),
            ],
        ) else {
            continue;
        };
        let maybe = match get_https_bytes_with_headers(
            client,
            lyric_url,
            Some(BROWSER_UA),
            &[("Referer", NETEASE_REFERER)],
            TIMEOUT_FAST,
        )
        .await
        {
            Ok(bytes) => bytes,
            Err(()) => return ProviderOutcome::Cooldown,
        };
        let Some(bytes) = maybe else {
            continue;
        };
        let out = parse_netease_lyric_payload(&bytes);
        if !matches!(out, ProviderOutcome::Miss) {
            return out;
        }
    }
    ProviderOutcome::Miss
}

fn parse_netease_lyric_payload(bytes: &[u8]) -> ProviderOutcome {
    let Ok(parsed) = parse_lyrics(bytes, false, LyricFormatKind::NetEaseJson) else {
        return ProviderOutcome::Miss;
    };
    wrap_parsed_lyrics("NetEase", parsed, false)
}

async fn fetch_qq_music(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let req = &ctx.req;
    for (title, artist) in provider_search_queries(req) {
        let query = format!("{} {}", title.trim(), artist.trim());
        let Ok(search_url) = Url::parse_with_params(
            QQ_SEARCH,
            &[
                ("w", query.trim()),
                ("format", "json"),
                ("p", "1"),
                ("n", "10"),
                ("cr", "1"),
                ("new_json", "1"),
            ],
        ) else {
            continue;
        };
        let maybe = match get_https_bytes_with_headers(
            client,
            search_url,
            Some(BROWSER_UA),
            &[("Referer", QQ_REFERER)],
            TIMEOUT_FAST,
        )
        .await
        {
            Ok(bytes) => bytes,
            Err(()) => return ProviderOutcome::Cooldown,
        };
        let Some(bytes) = maybe else {
            continue;
        };
        let Ok(sel) = catalog_select(&bytes, CatalogKind::QqSongMid, &catalog_query(req)) else {
            continue;
        };
        if sel.text.is_empty() {
            continue;
        }
        let Ok(lyric_url) = Url::parse_with_params(
            QQ_LYRIC,
            &[
                ("songmid", sel.text.as_str()),
                ("format", "json"),
                ("g_tk", "5381"),
                ("loginUin", "0"),
                ("hostUin", "0"),
                ("platform", "yqq"),
                ("needNewCode", "0"),
            ],
        ) else {
            continue;
        };
        let maybe = match get_https_bytes_with_headers(
            client,
            lyric_url,
            Some(BROWSER_UA),
            &[("Referer", QQ_REFERER)],
            TIMEOUT_FAST,
        )
        .await
        {
            Ok(bytes) => bytes,
            Err(()) => return ProviderOutcome::Cooldown,
        };
        let Some(bytes) = maybe else {
            continue;
        };
        let out = parse_qq_lyric_payload(&bytes);
        if !matches!(out, ProviderOutcome::Miss) {
            return out;
        }
    }
    ProviderOutcome::Miss
}

fn provider_search_queries(req: &LyricsFetchRequestJson) -> Vec<(String, String)> {
    let mut queries = generate_search_candidates(&req.title, &req.artist);
    if queries.is_empty() {
        queries.push((req.title.trim().to_owned(), String::new()));
    }
    queries
}

fn parse_qq_lyric_payload(bytes: &[u8]) -> ProviderOutcome {
    let Ok(root) = serde_json::from_slice::<serde_json::Value>(bytes) else {
        return ProviderOutcome::Miss;
    };
    let code = root
        .get("code")
        .and_then(serde_json::Value::as_i64)
        .unwrap_or_else(|| {
            root.get("retcode")
                .and_then(serde_json::Value::as_i64)
                .unwrap_or(0)
        });
    if code != 0 {
        return ProviderOutcome::Miss;
    }
    let Some(lyric_raw) = root
        .get("lyric")
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty())
    else {
        return ProviderOutcome::Miss;
    };
    let lyric = decode_qq_text(lyric_raw);
    if lyric.trim().is_empty() {
        return ProviderOutcome::Miss;
    }
    let trans = root
        .get("trans")
        .and_then(serde_json::Value::as_str)
        .map(decode_qq_text)
        .unwrap_or_default();
    let envelope = serde_json::json!({
        "lrc": { "lyric": lyric },
        "tlyric": { "lyric": trans }
    });
    let Ok(json) = serde_json::to_vec(&envelope) else {
        return ProviderOutcome::Miss;
    };
    let Ok(parsed) = parse_lyrics(&json, false, LyricFormatKind::NetEaseJson) else {
        return ProviderOutcome::Miss;
    };
    wrap_parsed_lyrics("QQ Music", parsed, false)
}

fn decode_qq_text(raw: &str) -> String {
    let decoded = decode_base64(raw.trim()).map_or_else(
        || raw.to_owned(),
        |bytes| String::from_utf8_lossy(&bytes).into_owned(),
    );
    decode_html_entities(&decoded)
}

fn lrclib_search_candidates(title: &str, artist: &str) -> Vec<(String, String)> {
    // Try the exact title first. LRCLIB search matches the full track name, so
    // stripping a parenthetical can hide a record that includes it
    // (e.g. a mashup title with the mix name in brackets).
    let raw_title = title.trim();
    let raw_artist = artist.trim();
    let mut candidates: Vec<(String, String)> = Vec::new();
    if !raw_title.is_empty() {
        candidates.push((raw_title.to_owned(), raw_artist.to_owned()));
    }
    for (q_title, q_artist) in generate_search_candidates(raw_title, raw_artist) {
        if !candidates.iter().any(|(ct, ca)| {
            ct.eq_ignore_ascii_case(&q_title) && ca.eq_ignore_ascii_case(&q_artist)
        }) {
            candidates.push((q_title, q_artist));
        }
    }
    candidates
}

async fn fetch_lrclib_candidates(client: &Client, req: &LyricsFetchRequestJson) -> ProviderOutcome {
    let candidates = lrclib_search_candidates(&req.title, &req.artist);
    for (q_title, q_artist) in &candidates {
        let out = fetch_lrclib_one(client, (q_title.as_str(), q_artist.as_str()), req).await;
        if !matches!(out, ProviderOutcome::Miss) {
            return out;
        }
    }
    ProviderOutcome::Miss
}

async fn fetch_lrclib_one(
    client: &Client,
    title_artist: (&str, &str),
    req: &LyricsFetchRequestJson,
) -> ProviderOutcome {
    let (title, artist) = title_artist;
    if !artist.trim().is_empty() {
        let hit = fetch_lrclib_exact(client, title, artist, req).await;
        if !matches!(hit, ProviderOutcome::Miss) {
            return hit;
        }
    }
    fetch_lrclib_search(client, title, artist, req).await
}

async fn fetch_lrclib_exact(
    client: &Client,
    title: &str,
    artist: &str,
    req: &LyricsFetchRequestJson,
) -> ProviderOutcome {
    let dur = req.duration_seconds.to_string();
    let Ok(url) = Url::parse_with_params(
        "https://lrclib.net/api/get",
        &[
            ("track_name", title),
            ("artist_name", artist),
            ("album_name", req.album.as_str()),
            ("duration", dur.as_str()),
        ],
    ) else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
        return ProviderOutcome::Cooldown;
    };
    maybe.map_or(ProviderOutcome::Miss, |b| {
        let Ok(item) = serde_json::from_slice::<serde_json::Value>(&b) else {
            return ProviderOutcome::Miss;
        };
        let out = pick_best_lrclib_item(
            &[item],
            LyricsLookupMeta {
                title: &req.title,
                artist: &req.artist,
                duration_secs: req.duration_seconds,
            },
        );
        // A single exact hit with squeezed/broken timings falls through to the
        // search list, which can hold a correctly timed record.
        let covered = matches!(
            &out,
            ProviderOutcome::Hit(hit)
                if lyrics_span_covers_duration(&hit.entry.lyrics, req.duration_seconds)
        );
        if covered { out } else { ProviderOutcome::Miss }
    })
}

async fn fetch_lrclib_search(
    client: &Client,
    title: &str,
    artist: &str,
    req: &LyricsFetchRequestJson,
) -> ProviderOutcome {
    let Ok(url) = Url::parse_with_params(
        "https://lrclib.net/api/search",
        &[("track_name", title), ("artist_name", artist)],
    ) else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe) = get_https_bytes(client, url, None, TIMEOUT_FAST).await else {
        return ProviderOutcome::Cooldown;
    };
    let Some(bytes) = maybe else {
        return ProviderOutcome::Miss;
    };
    let Ok(arr) = serde_json::from_slice::<Vec<serde_json::Value>>(&bytes) else {
        return ProviderOutcome::Miss;
    };
    pick_best_lrclib_item(
        &arr,
        LyricsLookupMeta {
            title: &req.title,
            artist: &req.artist,
            duration_secs: req.duration_seconds,
        },
    )
}

fn lrclib_parsed_lyrics(item: &serde_json::Value) -> Option<(ParsedLyrics, bool)> {
    // Word-synced `lyricsfile` data is preferred over `syncedLyrics`: the LRC
    // of word-synced records is sometimes stale or mismatched.
    if let Some(parsed) = lrclib_word_sync_lyrics(item) {
        return Some((parsed, true));
    }
    let synced = item
        .get("syncedLyrics")
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty())?;
    match parse_structured_lyrics_payload(synced.as_bytes()) {
        ProviderPayloadResult::Parsed(_, parsed) => Some((parsed, false)),
        _ => None,
    }
}

fn pick_best_lrclib_item(
    items: &[serde_json::Value],
    meta: LyricsLookupMeta<'_>,
) -> ProviderOutcome {
    // Ranking key (smaller is better): records whose timing spans the track
    // duration first (skips squeezed/broken timings), then closest duration,
    // then word-synced `lyricsfile` over plain `syncedLyrics`.
    let mut best: Option<((bool, i64, i8), ParsedLyrics)> = None;
    for item in items {
        if !lyrics_candidate_matches(item, meta) {
            continue;
        }
        let Some((parsed, has_words)) = lrclib_parsed_lyrics(item) else {
            continue;
        };
        let Some(diff) = lrclib_duration_diff(item, meta.duration_secs) else {
            continue;
        };
        let uncovered = !lyrics_span_covers_duration(&parsed, meta.duration_secs);
        let key = (uncovered, diff, -i8::from(has_words));
        if best.as_ref().is_none_or(|(best_key, _)| key < *best_key) {
            best = Some((key, parsed));
        }
    }
    let Some((_, parsed)) = best else {
        return ProviderOutcome::Miss;
    };
    wrap_parsed_lyrics("LRCLIB", parsed, false)
}

fn lrclib_word_sync_lyrics(item: &serde_json::Value) -> Option<ParsedLyrics> {
    let raw = item.get("lyricsfile").and_then(serde_json::Value::as_str)?;
    if raw.trim().is_empty() {
        return None;
    }
    let mut parsed = parse_lrclib_lyricsfile(raw)?;
    let text_buf = &parsed.text;
    parsed.lines.retain(|line| {
        let start = line.utf8_offset as usize;
        let end = start.saturating_add(line.utf8_len as usize);
        let text = text_buf.get(start..end).unwrap_or("");
        !vnotch_core::lyrics::is_credit_header_line(text, line.start_ticks)
    });
    if parsed.lines.is_empty() {
        return None;
    }
    Some(parsed)
}

fn lrclib_duration_diff(item: &serde_json::Value, target_secs: i64) -> Option<i64> {
    let cand = item
        .get("duration")
        .and_then(serde_json::Value::as_f64)
        .unwrap_or(0.0);
    if target_secs <= 0 || cand <= 0.0 {
        return Some(0);
    }
    #[allow(
        clippy::cast_possible_truncation,
        clippy::cast_precision_loss,
        reason = "Duration diff in seconds fits in f64/i64"
    )]
    let diff = (cand - (target_secs as f64)).abs() as i64;
    (diff <= 15).then_some(diff)
}

pub(crate) async fn fetch_musixmatch_token(client: &Client) -> Option<String> {
    let url = Url::parse(
        "https://apic-desktop.musixmatch.com/ws/1.1/token.get?app_id=web-desktop-app-v1.0",
    )
    .ok()?;
    let bytes = send_mxm_bytes(client, url).await?;
    let root: serde_json::Value = serde_json::from_slice(&bytes).ok()?;
    root.get("message")?
        .get("body")?
        .get("user_token")?
        .as_str()
        .map(str::trim)
        .filter(|t| !t.is_empty() && *t != "UpgradeOnlyUpgradeOnlyUpgradeOnlyUpgradeOnly")
        .map(str::to_owned)
}

async fn send_mxm_bytes(client: &Client, url: Url) -> Option<Vec<u8>> {
    let resp = client
        .get(url)
        .header("User-Agent", BROWSER_UA)
        .header("Cookie", "AWSELBCORS=0; AWSELB=0")
        .header("Accept", "application/json")
        .timeout(TIMEOUT_FAST)
        .send()
        .await
        .ok()?;
    if !resp.status().is_success() {
        return None;
    }
    read_limited_bytes(resp, MAX_TEXT_RESPONSE_BYTES).await
}

async fn fetch_musixmatch_direct(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let Some(token) = ctx.host.get_or_fetch_mxm_token(client).await else {
        return ProviderOutcome::Miss;
    };
    let dur = ctx.req.duration_seconds.max(1).to_string();
    let title = strip_title_extras(&ctx.req.title, false);
    let Ok(url) = Url::parse_with_params(
        "https://apic-desktop.musixmatch.com/ws/1.1/macro.subtitles.get",
        &[
            ("format", "json"),
            ("namespace", "lyrics_richsynched"),
            ("subtitle_format", "lrc"),
            ("app_id", "web-desktop-app-v1.0"),
            ("usertoken", token.as_str()),
            ("q_artist", ctx.req.artist.trim()),
            ("q_track", title.as_str()),
            ("q_duration", dur.as_str()),
            ("f_subtitle_length", dur.as_str()),
        ],
    ) else {
        return ProviderOutcome::Miss;
    };
    let Some(bytes) = send_mxm_bytes(client, url).await else {
        return ProviderOutcome::Miss;
    };
    resolve_mxm_macro_outcome(
        client,
        &token,
        parse_musixmatch_macro_payload(&bytes, ctx.meta()),
    )
    .await
}

async fn resolve_mxm_macro_outcome(
    client: &Client,
    token: &str,
    macro_res: MusixmatchMacroResult,
) -> ProviderOutcome {
    match macro_res {
        MusixmatchMacroResult::Lyrics(tier, lyrics) => ProviderOutcome::Hit(ProviderHit {
            tier,
            entry: LyricsCacheEntry {
                provider: "Musixmatch".to_owned(),
                lyrics,
            },
        }),
        MusixmatchMacroResult::NeedsRichsyncFetch {
            track_id,
            line_fallback,
        } => {
            if let Some(rich) = fetch_mxm_richsync_by_id(client, token, track_id).await {
                return wrap_parsed_lyrics("Musixmatch", rich, false);
            }
            line_fallback.map_or(ProviderOutcome::Miss, |fb| {
                wrap_parsed_lyrics("Musixmatch", fb, false)
            })
        }
        MusixmatchMacroResult::Empty => ProviderOutcome::Miss,
    }
}

async fn fetch_mxm_richsync_by_id(
    client: &Client,
    token: &str,
    track_id: i64,
) -> Option<ParsedLyrics> {
    let tid = track_id.to_string();
    let url = Url::parse_with_params(
        "https://apic-desktop.musixmatch.com/ws/1.1/track.richsync.get",
        &[
            ("format", "json"),
            ("app_id", "web-desktop-app-v1.0"),
            ("usertoken", token),
            ("track_id", tid.as_str()),
        ],
    )
    .ok()?;
    let bytes = send_mxm_bytes(client, url).await?;
    parse_musixmatch_richsync_envelope(&bytes)
}

async fn fetch_genius(client: &Client, ctx: &SharedLookupContext) -> ProviderOutcome {
    let q = clean_query(&ctx.req.title, &ctx.req.artist, " ");
    let Ok(search_url) =
        Url::parse_with_params("https://genius.com/api/search/multi", &[("q", q.as_str())])
    else {
        return ProviderOutcome::Miss;
    };
    let Ok(maybe_search) =
        get_https_bytes(client, search_url, Some(BROWSER_UA), TIMEOUT_SCRAPE).await
    else {
        return ProviderOutcome::Cooldown;
    };
    let Some(search_bytes) = maybe_search else {
        return ProviderOutcome::Miss;
    };
    let Some(song_url_str) = extract_genius_song_url(&search_bytes, ctx.meta()) else {
        return ProviderOutcome::Miss;
    };
    let Ok(song_url) = Url::parse(&song_url_str) else {
        return ProviderOutcome::Miss;
    };
    let Ok(Some(html_bytes)) =
        get_https_bytes(client, song_url, Some(BROWSER_UA), TIMEOUT_SCRAPE).await
    else {
        return ProviderOutcome::Miss;
    };
    let Ok(html) = std::str::from_utf8(&html_bytes) else {
        return ProviderOutcome::Miss;
    };
    wrap_payload_outcome(
        "Genius",
        extract_genius_lyrics_html(html, ctx.req.duration_seconds),
    )
}

fn clean_query(title: &str, artist: &str, sep: &str) -> String {
    let t = strip_title_extras(title, false);
    let a = lyrics_normalize_for_matching(artist);
    if a.is_empty() {
        t
    } else {
        format!("{a}{sep}{t}")
    }
}

fn lookup_meta(req: &LyricsFetchRequestJson) -> LyricsLookupMeta<'_> {
    LyricsLookupMeta {
        title: req.title.trim(),
        artist: req.artist.trim(),
        duration_secs: req.duration_seconds,
    }
}

fn catalog_query(req: &LyricsFetchRequestJson) -> CatalogQuery<'_> {
    CatalogQuery {
        title: req.title.trim(),
        artist: req.artist.trim(),
        album: req.album.trim(),
        target_ms: req.duration_seconds.max(0) * 1000,
        context_bytes: &[],
        context_id: 0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const DIRECT_TEST_PROVIDERS: [&str; 7] = [
        "BiniLyrics",
        "BetterLyrics Portato",
        "Qobuzify",
        "PaxSenix: Spotify",
        "PaxSenix: Musixmatch",
        "LyricsPlus",
        "Unison",
    ];

    #[test]
    fn direct_providers_reject_unverified_or_mismatched_identity() {
        let meta = LyricsLookupMeta {
            title: "Nothing 4 Free",
            artist: "Stick",
            duration_secs: 158,
        };
        for provider in DIRECT_TEST_PROVIDERS {
            for artist in ["Other Artist", "Stick Tribute", ""] {
                let bytes = serde_json::to_vec(&serde_json::json!({
                    "title": meta.title, "artist": artist, "syncedLyrics": "[00:01.00]wrong"
                }))
                .unwrap();
                assert!(matches!(
                    wrap_matched_payload(provider, &bytes, meta),
                    ProviderOutcome::Miss
                ));
            }
            assert!(matches!(
                wrap_matched_payload(provider, b"[00:01.00]unverified", meta),
                ProviderOutcome::Miss
            ));
            let bytes = serde_json::to_vec(&serde_json::json!({
                "title": meta.title, "artist": meta.artist, "syncedLyrics": "[00:01.00]correct"
            }))
            .unwrap();
            assert!(matches!(
                wrap_matched_payload(provider, &bytes, meta),
                ProviderOutcome::Hit(_)
            ));
        }
    }

    #[test]
    fn betterlyrics_ttml_only_response_is_accepted() {
        let payload = serde_json::json!({
            "ttml": "<tt xmlns=\"http://www.w3.org/ns/ttml\"><body><div>\
                <p begin=\"00:01.500\" end=\"00:04.000\">\
                <span begin=\"00:01.500\" end=\"00:02.500\">Hello </span>\
                <span begin=\"00:02.500\" end=\"00:04.000\">world</span>\
                </p></div></body></tt>"
        });
        let bytes = serde_json::to_vec(&payload).unwrap();
        let out = wrap_payload_outcome(
            "BetterLyrics",
            parse_structured_lyrics_payload(&bytes),
        );
        assert!(matches!(out, ProviderOutcome::Hit(hit)
            if hit.tier >= LyricsSyncTier::Word && hit.entry.lyrics.text == "Hello world"));
    }

    #[test]
    fn binilyrics_selects_word_timed_matching_result_and_handles_collaborators() {
        let meta = LyricsLookupMeta {
            title: "Raindance",
            artist: "Dave",
            duration_secs: 220,
        };
        let results = vec![
            serde_json::json!({
                "track_name": "Raindance (Mixed)", "artist_name": "Dave, Tems",
                "duration": 173, "timing_type": "word",
                "lyricsUrl": "https://lrc.red/s/WRONGDURATION.ttml"
            }),
            serde_json::json!({
                "track_name": "Raindance", "artist_name": "Other Artist",
                "duration": 220, "timing_type": "word",
                "lyricsUrl": "https://lrc.red/s/WRONGARTIST.ttml"
            }),
            serde_json::json!({
                "track_name": "Raindance", "artist_name": "Dave, Tems",
                "duration": 220, "timing_type": "line",
                "lyricsUrl": "https://lrc.red/s/LINE.ttml"
            }),
            serde_json::json!({
                "track_name": "Raindance", "artist_name": "Dave, Tems",
                "duration": 220, "timing_type": "word",
                "lyricsUrl": "https://lrc.red/s/WORD.ttml"
            }),
        ];
        assert_eq!(
            choose_binilyrics_url(&results, meta).as_deref(),
            Some("https://lrc.red/s/WORD.ttml")
        );
    }

    #[test]
    fn kugou_metadata_does_not_match_partial_titles_or_other_singers() {
        let meta = LyricsLookupMeta {
            title: "Emdiroi",
            artist: "Luan Yungg",
            duration_secs: 173,
        };
        for (song, singer) in [(meta.title, "Other Artist"), ("Emdiroi Again", meta.artist)] {
            assert!(!lyrics_candidate_matches(
                &serde_json::json!({
                    "song": song, "singer": singer, "duration": 173_000
                }),
                meta
            ));
        }
        assert!(lyrics_candidate_matches(
            &serde_json::json!({
                "song": meta.title, "singer": meta.artist, "duration": 173_000
            }),
            meta
        ));
    }

    #[test]
    fn betterlyrics_kugou_payload_and_auth_error_are_classified() {
        let kugou = br#"{"lyrics":"[00:01.00]hello\n[00:05.00]world"}"#;
        assert!(matches!(
            parse_structured_lyrics_payload(kugou),
            vnotch_core::lyrics::ProviderPayloadResult::Parsed(LyricsSyncTier::Line, ref parsed)
                if parsed.lines.len() == 2
        ));
        let auth = br#"{"error":"API key required","message":"Uncached queries require a valid API key"}"#;
        assert_eq!(
            parse_structured_lyrics_payload(auth),
            vnotch_core::lyrics::ProviderPayloadResult::Empty
        );
        assert!(matches!(
            wrap_payload_outcome("BetterLyrics Portato", parse_structured_lyrics_payload(auth)),
            ProviderOutcome::Miss
        ));
    }

    #[test]
    fn fallback_outcomes_keep_healthy_primary_and_use_fallback_hit() {
        let hit = || ProviderOutcome::Hit(ProviderHit {
            tier: LyricsSyncTier::Line,
            entry: LyricsCacheEntry {
                provider: "BetterLyrics".to_owned(),
                lyrics: ParsedLyrics::default(),
            },
        });
        assert!(matches!(
            combine_provider_outcomes(ProviderOutcome::Miss, ProviderOutcome::Cooldown),
            ProviderOutcome::Miss
        ));
        assert!(matches!(
            combine_provider_outcomes(ProviderOutcome::Cooldown, hit()),
            ProviderOutcome::Hit(_)
        ));
        assert!(matches!(
            combine_provider_outcomes(ProviderOutcome::Miss, hit()),
            ProviderOutcome::Hit(_)
        ));
        assert!(matches!(
            combine_provider_outcomes(ProviderOutcome::Cooldown, ProviderOutcome::Cooldown),
            ProviderOutcome::Cooldown
        ));
        assert!(matches!(
            combine_provider_outcomes(ProviderOutcome::Cooldown, ProviderOutcome::Miss),
            ProviderOutcome::Miss
        ));
    }

    #[test]
    fn binilyrics_retries_without_album_and_with_primary_artist_when_needed() {
        let req = |artist: &str, album: &str| LyricsFetchRequestJson {
            title: "Idol".to_owned(),
            artist: artist.to_owned(),
            album: album.to_owned(),
            duration_seconds: 213,
            provider_order: String::new(),
            spotify_track_id: String::new(),
            youtube_video_id: String::new(),
            find_word_timing: true,
            exclude_providers: String::new(),
        };
        assert_eq!(
            binilyrics_lookup_attempts(&req("YOASOBI", "THE BOOK")),
            vec![
                ("Idol".to_owned(), "YOASOBI".to_owned(), "THE BOOK".to_owned()),
                ("Idol".to_owned(), "YOASOBI".to_owned(), String::new()),
            ]
        );
        assert_eq!(
            binilyrics_lookup_attempts(&req("Dave, Tems", "")),
            vec![
                ("Idol".to_owned(), "Dave, Tems".to_owned(), String::new()),
                ("Idol".to_owned(), "Dave".to_owned(), String::new()),
            ]
        );
        assert_eq!(
            binilyrics_lookup_attempts(&req("YOASOBI", "")),
            vec![("Idol".to_owned(), "YOASOBI".to_owned(), String::new())]
        );
    }

    #[test]
    fn lrclib_search_candidates_try_the_exact_title_first() {
        let candidates = lrclib_search_candidates(
            "I Smoked Away My Brain (I'm God x Demons Mashup)",
            "A$AP Rocky",
        );
        assert_eq!(
            candidates.first(),
            Some(&(
                "I Smoked Away My Brain (I'm God x Demons Mashup)".to_owned(),
                "A$AP Rocky".to_owned()
            ))
        );
        let lowered: Vec<(String, String)> = candidates
            .iter()
            .map(|(t, a)| (t.to_lowercase(), a.to_lowercase()))
            .collect();
        let unique: std::collections::HashSet<_> = lowered.iter().collect();
        assert_eq!(unique.len(), candidates.len());
        assert!(lrclib_search_candidates("   ", "Artist").is_empty());
    }

    #[test]
    fn lrclib_search_keeps_original_artist_when_query_falls_back_to_title_only() {
        let meta = LyricsLookupMeta {
            title: "NHIEULUC - Remix Version",
            artist: "kidsai",
            duration_secs: 188,
        };
        let wrong = serde_json::json!({
            "trackName": meta.title, "artistName": "Other Artist", "duration": 188,
            "syncedLyrics": "[00:01.00] Wrong lyrics"
        });
        assert!(matches!(
            pick_best_lrclib_item(std::slice::from_ref(&wrong), meta),
            ProviderOutcome::Miss
        ));
        let right = serde_json::json!({
            "trackName": meta.title, "artistName": "kidsai", "duration": 190,
            "syncedLyrics": "[00:01.00] Correct lyrics"
        });
        assert!(matches!(pick_best_lrclib_item(&[wrong, right], meta),
            ProviderOutcome::Hit(ref hit) if hit.entry.lyrics.text.contains("Correct lyrics")));
    }

    #[test]
    fn lrclib_prefers_word_synced_lyricsfile_over_stale_lrc() {
        let meta = LyricsLookupMeta {
            title: "Idol",
            artist: "YOASOBI",
            duration_secs: 213,
        };
        let lyricsfile = "version: '1.0'\nmetadata:\n  title: Idol\n  artist: YOASOBI\n  duration_ms: 213000\nlines:\n- text: Couldn't beat her smile,\n  start_ms: 550\n  end_ms: 1650\n  words:\n  - text: 'Couldn''t '\n    start_ms: 550\n  - text: 'beat '\n    start_ms: 1123\n  - text: 'her '\n    start_ms: 1326\n  - text: 'smile,'\n    start_ms: 1430\n- text: Last line ends here\n  start_ms: 211000\n  end_ms: 213000\n";
        let item = serde_json::json!({
            "trackName": "Idol",
            "artistName": "YOASOBI",
            "duration": 213,
            "hasWordSync": true,
            "lyricsfile": lyricsfile,
            "syncedLyrics": "[00:01.00]stale line"
        });
        let ProviderOutcome::Hit(hit) = pick_best_lrclib_item(&[item], meta) else {
            panic!("LRCLIB word-sync hit expected");
        };
        assert_eq!(hit.tier, LyricsSyncTier::Word);
        assert!(hit.entry.lyrics.text.contains("Couldn't beat her smile"));
        assert!(!hit.entry.lyrics.text.contains("stale line"));
        assert_eq!(hit.entry.lyrics.line_words(&hit.entry.lyrics.lines[0]).len(), 4);
    }

    #[test]
    fn qobuzify_primary_artist_drops_featured_collaborators() {
        assert_eq!(
            primary_artist_for_lookup("The Weeknd, Playboi Carti"),
            "The Weeknd"
        );
        assert_eq!(
            primary_artist_for_lookup("Lady Gaga feat. Bruno Mars"),
            "Lady Gaga"
        );
        assert_eq!(primary_artist_for_lookup("Bôa"), "Bôa");
        assert_eq!(primary_artist_for_lookup(""), "");
    }

    #[test]
    fn qobuzify_rejects_a_remix_timeline_that_does_not_cover_the_track() {
        let meta = LyricsLookupMeta {
            title: "Timeless",
            artist: "The Weeknd, Playboi Carti",
            duration_secs: 256,
        };
        let remix = serde_json::json!({
            "ok": true,
            "track": {"name": "Timeless", "artist": meta.artist},
            "lyrics": {"available": true, "synced": true, "type": "Syllable", "data": {
                "Type": "Syllable", "StartTime": 23.86, "Content": [{
                    "Lead": {"StartTime": 23.86, "EndTime": 200.173, "Syllables": [
                        {"Text": "wrong", "StartTime": 23.86, "EndTime": 200.173}
                    ]}
                }]
            }}
        });
        let bytes = serde_json::to_vec(&remix).unwrap();
        assert!(matches!(
            qobuzify_parse_and_validate(&bytes, meta, true),
            ProviderOutcome::Miss
        ));

        let original = serde_json::json!({
            "ok": true,
            "track": {"name": "Timeless", "artist": meta.artist},
            "lyrics": {"available": true, "synced": true, "type": "Syllable", "data": {
                "Type": "Syllable", "StartTime": 18.92, "Content": [{
                    "Lead": {"StartTime": 18.92, "EndTime": 227.958, "Syllables": [
                        {"Text": "right", "StartTime": 18.92, "EndTime": 227.958}
                    ]}
                }]
            }}
        });
        let bytes = serde_json::to_vec(&original).unwrap();
        assert!(matches!(
            qobuzify_parse_and_validate(&bytes, meta, true),
            ProviderOutcome::Hit(_)
        ));
    }

    #[test]
    fn netease_lyric_payload_parses_word_timing_and_translation() {
        use vnotch_core::lyrics::parser::AUX_KIND_TRANSLATION;
        let payload = serde_json::json!({
            "lrc": {"lyric": "[00:01.00]hello\n[00:05.00]world"},
            "tlyric": {"lyric": "[00:01.00]xin chao\n[00:05.00]the gioi"},
            "yrc": {"lyric": "[1000,2000](1000,500,0)hel(1500,500,0)lo\n[5000,2000](5000,1000,0)world"}
        });
        let bytes = serde_json::to_vec(&payload).unwrap();
        let ProviderOutcome::Hit(hit) = parse_netease_lyric_payload(&bytes) else {
            panic!("NetEase hit expected");
        };
        assert_eq!(hit.entry.provider, "NetEase");
        assert!(hit.tier >= LyricsSyncTier::Word);
        assert_eq!(hit.entry.lyrics.lines.len(), 2);
        assert!(hit.entry.lyrics.lines[0].word_count > 0);
        assert_eq!(
            hit.entry.lyrics.line_aux(0, AUX_KIND_TRANSLATION),
            Some("xin chao")
        );
        assert_eq!(
            hit.entry.lyrics.line_aux(1, AUX_KIND_TRANSLATION),
            Some("the gioi")
        );
    }

    #[test]
    fn qq_music_payload_decodes_base64_lrc_and_translation() {
        use vnotch_core::lyrics::parser::AUX_KIND_TRANSLATION;
        let payload = serde_json::json!({
            "code": 0,
            "retcode": 0,
            "lyric": "WzAwOjAxLjAwXWhlbGxvClswMDowNS4wMF13b3JsZA==",
            "trans": "WzAwOjAxLjAwXXhpbiBjaGFvClswMDowNS4wMF10aGUgZ2lvaQ=="
        });
        let bytes = serde_json::to_vec(&payload).unwrap();
        let ProviderOutcome::Hit(hit) = parse_qq_lyric_payload(&bytes) else {
            panic!("QQ Music hit expected");
        };
        assert_eq!(hit.entry.provider, "QQ Music");
        assert_eq!(hit.tier, LyricsSyncTier::Line);
        assert_eq!(hit.entry.lyrics.line_aux(0, AUX_KIND_TRANSLATION), Some("xin chao"));
        assert_eq!(hit.entry.lyrics.line_aux(1, AUX_KIND_TRANSLATION), Some("the gioi"));
        let error = serde_json::to_vec(&serde_json::json!({"retcode": -1901})).unwrap();
        assert!(matches!(parse_qq_lyric_payload(&error), ProviderOutcome::Miss));
    }
}
