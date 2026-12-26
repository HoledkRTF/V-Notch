//! Lyrics provider ordering, sync-tier classification, parallel race arbiter, and search candidate generation.

use super::matching::{clean_artist_span, is_generic_platform_name, strip_title_extras};
use super::parser::ParsedLyrics;

/// Total number of supported lyrics providers.
pub const LYRICS_PROVIDER_COUNT: usize = 19;

/// Supported lyrics providers ordered by default preference.
#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum LyricsProvider {
    /// `BiniLyrics` (`lyrics-api.binimum.org` / `lrc.red` TTML).
    BiniLyrics = 0,
    /// `BetterLyrics` (`lyrics-api.boidu.dev` TTML/JSON).
    BetterLyrics = 1,
    /// `BetterLyrics Portato` (`lyrics-api.boidu.dev/qq` word-timed QRC/JSON).
    BetterLyricsPortato = 2,
    /// `PaxSenix` (`lyrics.paxsenix.org` Apple Music TTML/v2).
    PaxSenix = 3,
    /// `PaxSenix: Spotify` (`lyrics.paxsenix.org/spotify`).
    PaxSenixSpotify = 4,
    /// `PaxSenix: Musixmatch` (`lyrics.paxsenix.org/musixmatch`).
    PaxSenixMusixmatch = 5,
    /// `LyricsPlus` (`KPoe` / `YouLy+` v2 word/line JSON).
    LyricsPlus = 6,
    /// `SimpMusic` (`api-lyrics.simpmusic.org` `richSync` / LRC).
    SimpMusic = 7,
    /// `Unison` (`unison.boidu.dev` community word/line lyrics).
    Unison = 8,
    /// `YouTube captions` (`InnerTube` `TimedText` / `JSON3`).
    YouTubeCaptions = 9,
    /// `YouTube Music` (`InnerTube` `MPLYt` `timedLyricsData`).
    YouTubeMusic = 10,
    /// `Megalobiz` (`megalobiz.com` LRC scraper).
    Megalobiz = 11,
    /// `KuGou` (`lyrics.kugou.com` word-timed KRC / LRC).
    KuGou = 12,
    /// `LRCLIB` (`lrclib.net` synced LRC).
    Lrclib = 13,
    /// `Musixmatch` (`apic-desktop.musixmatch.com` `RichSync` / LRC).
    Musixmatch = 14,
    /// `Genius` (`genius.com` plain-text fallback).
    Genius = 15,
    /// `Qobuzify` (`api.qobuzify.app` syllable-timed JSON).
    Qobuzify = 16,
    /// `NetEase` (`music.163.com` YRC/LRC with translation and romanization).
    NetEase = 17,
    /// `QQ Music` (`c.y.qq.com` LRC with translation).
    QqMusic = 18,
}

impl LyricsProvider {
    /// Canonical display strings ordered by default priority.
    pub const NAMES: [&'static str; LYRICS_PROVIDER_COUNT] = [
        "BiniLyrics",
        "BetterLyrics",
        "BetterLyrics Portato",
        "PaxSenix",
        "PaxSenix: Spotify",
        "PaxSenix: Musixmatch",
        "LyricsPlus",
        "SimpMusic",
        "Unison",
        "YouTube captions",
        "YouTube Music",
        "Megalobiz",
        "KuGou",
        "LRCLIB",
        "Musixmatch",
        "Genius",
        "Qobuzify",
        "NetEase",
        "QQ Music",
    ];

    /// Converts a raw provider index (`0..19`) into [`LyricsProvider`].
    #[must_use]
    pub const fn from_index(idx: u8) -> Option<Self> {
        match idx {
            0 => Some(Self::BiniLyrics),
            1 => Some(Self::BetterLyrics),
            2 => Some(Self::BetterLyricsPortato),
            3 => Some(Self::PaxSenix),
            4 => Some(Self::PaxSenixSpotify),
            5 => Some(Self::PaxSenixMusixmatch),
            6 => Some(Self::LyricsPlus),
            7 => Some(Self::SimpMusic),
            8 => Some(Self::Unison),
            9 => Some(Self::YouTubeCaptions),
            10 => Some(Self::YouTubeMusic),
            11 => Some(Self::Megalobiz),
            12 => Some(Self::KuGou),
            13 => Some(Self::Lrclib),
            14 => Some(Self::Musixmatch),
            15 => Some(Self::Genius),
            16 => Some(Self::Qobuzify),
            17 => Some(Self::NetEase),
            18 => Some(Self::QqMusic),
            _ => None,
        }
    }

    /// Display name for this provider.
    #[must_use]
    pub const fn as_str(self) -> &'static str {
        Self::NAMES[self as usize]
    }

    /// Returns `true` when this provider's primary catalog supplies word/syllable timing.
    #[must_use]
    pub const fn is_word_capable(self) -> bool {
        matches!(
            self,
            Self::BiniLyrics
                | Self::BetterLyrics
                | Self::BetterLyricsPortato
                | Self::PaxSenix
                | Self::PaxSenixSpotify
                | Self::PaxSenixMusixmatch
                | Self::LyricsPlus
                | Self::SimpMusic
                | Self::Unison
                | Self::KuGou
                | Self::NetEase
                | Self::Musixmatch
                | Self::Qobuzify
        )
    }

    /// Returns `true` when this provider supplies real timestamped line or word synchronization.
    #[must_use]
    pub const fn is_synced_capable(self) -> bool {
        !matches!(self, Self::Genius)
    }
}

/// Synchronization granularity tier ordered strictly `Plain < Line < Word < Syllable`.
#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum LyricsSyncTier {
    /// Untimed plain lyrics paced across track duration (`Genius` fallback).
    Plain = 0,
    /// Line-by-line timestamped synchronization.
    Line = 1,
    /// Word-by-word karaoke synchronization.
    Word = 2,
    /// Syllable-level karaoke synchronization.
    Syllable = 3,
}

/// Classifies parsed lyrics into [`LyricsSyncTier`] (`Syllable > Word > Line > Plain`), or `None` if empty.
#[must_use]
pub fn classify_sync_tier(
    lyrics: &ParsedLyrics,
    is_plain_fallback: bool,
) -> Option<LyricsSyncTier> {
    if lyrics.lines.is_empty() {
        return None;
    }
    if lyrics.lines.iter().any(|l| l.word_count > 0) {
        if lyrics.lines.iter().any(|line| {
            let text = lyrics.line_text(line);
            lyrics.line_words(line).windows(2).any(|spans| {
                let end = spans[0].utf8_offset.saturating_add(spans[0].utf8_len) as usize;
                let start = spans[1].utf8_offset as usize;
                end == start
                    && text
                        .get(..end)
                        .and_then(|s| s.chars().next_back())
                        .is_some_and(char::is_alphanumeric)
                    && text
                        .get(start..)
                        .and_then(|s| s.chars().next())
                        .is_some_and(char::is_alphanumeric)
            })
        }) {
            return Some(LyricsSyncTier::Syllable);
        }
        return Some(LyricsSyncTier::Word);
    }
    if is_plain_fallback {
        Some(LyricsSyncTier::Plain)
    } else {
        Some(LyricsSyncTier::Line)
    }
}

/// Match confidence from how well the lyric timing span fits the track duration.
///
/// Ordered `Unfit < Unverified < Partial < Verified < Exact`. The race arbiter
/// ranks confidence ahead of sync tier, so a verified line-synced record beats
/// an unknown-duration or different-cut word/syllable record, and a record whose
/// timing ends very close to the track duration beats a looser verified record.
#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum LyricsMatchConfidence {
    /// Timing ends far before the track: likely a different cut.
    Unfit = 0,
    /// Track duration or lyric timing end is unknown; fit cannot be checked.
    Unverified = 1,
    /// Timing span fits the track loosely.
    Partial = 2,
    /// Timing span ends close to the track duration.
    Verified = 3,
    /// Timing span ends within a tight tolerance of the track duration.
    Exact = 4,
}

/// Returns the end time in seconds of the last timed lyric line or word.
#[must_use]
pub fn lyrics_timing_end_secs(lyrics: &ParsedLyrics) -> f64 {
    let last_line_end = lyrics.lines.last().map_or(0, |line| {
        let words = lyrics.line_words(line);
        words
            .last()
            .map_or(line.start_ticks, |word| line.start_ticks.max(word.end_ticks))
    });
    let last_word_end = lyrics.words.last().map_or(0, |word| word.end_ticks);
    last_line_end.max(last_word_end).max(0) as f64 / 10_000_000.0
}

/// Grades a lyric candidate against the requested track duration.
///
/// Returns `None` only when the lyrics have no lines. A mismatching span is
/// graded [`LyricsMatchConfidence::Unfit`] so it can still be a last-resort
/// fallback, but any better-fitting candidate wins over it.
#[must_use]
pub fn candidate_match_confidence(
    lyrics: &ParsedLyrics,
    duration_secs: i64,
) -> Option<LyricsMatchConfidence> {
    if lyrics.lines.is_empty() {
        return None;
    }
    if duration_secs <= 0 {
        return Some(LyricsMatchConfidence::Unverified);
    }
    let end_secs = lyrics_timing_end_secs(lyrics);
    if end_secs <= 0.0 {
        return Some(LyricsMatchConfidence::Unverified);
    }
    let duration = duration_secs as f64;
    let uncovered = duration - end_secs;
    if uncovered > 50.0 && uncovered * 5.0 > duration {
        return Some(LyricsMatchConfidence::Unfit);
    }
    let tolerance = (duration * 0.10).max(12.0);
    if uncovered.abs() > tolerance {
        return Some(LyricsMatchConfidence::Partial);
    }
    let exact_tolerance = (duration * 0.05).max(10.0);
    Some(if uncovered.abs() <= exact_tolerance {
        LyricsMatchConfidence::Exact
    } else {
        LyricsMatchConfidence::Verified
    })
}

/// Deterministic race arbiter prioritizing `confidence > Syllable > Word > Line > Plain`,
/// breaking ties by user rank order.
#[derive(Debug)]
pub struct LyricsRaceArbiter<T> {
    providers: Vec<LyricsProvider>,
    completed_mask: u32,
    best: Option<(usize, LyricsSyncTier, LyricsMatchConfidence, T)>,
}

impl<T> LyricsRaceArbiter<T> {
    /// Creates an arbiter for the ordered provider indices in `order`.
    #[must_use]
    pub fn new(order: &[u8]) -> Self {
        let providers = order
            .iter()
            .take(LYRICS_PROVIDER_COUNT)
            .filter_map(|&idx| LyricsProvider::from_index(idx))
            .collect();
        Self {
            providers,
            completed_mask: 0,
            best: None,
        }
    }

    /// Number of providers tracked by this race.
    #[must_use]
    pub fn len(&self) -> usize {
        self.providers.len()
    }

    /// Returns `true` if no providers are tracked.
    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.providers.is_empty()
    }

    /// Records completion of `rank_pos`, returning `true` when `hit` became the new best candidate.
    /// Treats the hit as [`LyricsMatchConfidence::Verified`].
    pub fn record_outcome(&mut self, rank_pos: usize, hit: Option<(LyricsSyncTier, T)>) -> bool {
        self.record_graded_outcome(rank_pos, LyricsMatchConfidence::Verified, hit)
    }

    /// Records completion of `rank_pos` with a match-confidence grade.
    /// A hit replaces the current best when `(confidence, tier)` is higher, or on an
    /// equal pair when `rank_pos` is lower.
    pub fn record_graded_outcome(
        &mut self,
        rank_pos: usize,
        confidence: LyricsMatchConfidence,
        hit: Option<(LyricsSyncTier, T)>,
    ) -> bool {
        if rank_pos >= self.providers.len() {
            return false;
        }
        self.completed_mask |= 1u32 << rank_pos;
        let Some((tier, val)) = hit else {
            return false;
        };
        let replaces = self.best.as_ref().is_none_or(
            |&(best_pos, best_tier, best_conf, _)| {
                (confidence, tier) > (best_conf, best_tier)
                    || ((confidence, tier) == (best_conf, best_tier) && rank_pos < best_pos)
            },
        );
        if replaces {
            self.best = Some((rank_pos, tier, confidence, val));
        }
        replaces
    }

    /// Returns a reference to the current best `(tier, value)`.
    #[must_use]
    pub fn best_ref(&self) -> Option<(LyricsSyncTier, &T)> {
        self.best
            .as_ref()
            .map(|&(_, tier, _, ref val)| (tier, val))
    }

    /// Returns the match confidence of the current best candidate.
    #[must_use]
    pub fn best_confidence(&self) -> Option<LyricsMatchConfidence> {
        self.best.as_ref().map(|&(_, _, conf, _)| conf)
    }

    /// Returns `true` if a word- or syllable-synced hit has already been recorded.
    #[must_use]
    pub fn has_word_hit(&self) -> bool {
        self.best
            .as_ref()
            .is_some_and(|&(_, tier, _, _)| tier >= LyricsSyncTier::Word)
    }

    /// Returns `true` if a syllable-synced hit has already been recorded.
    #[must_use]
    pub fn has_syllable_hit(&self) -> bool {
        self.best
            .as_ref()
            .is_some_and(|&(_, tier, _, _)| tier == LyricsSyncTier::Syllable)
    }

    /// Returns `true` when a syllable hit awaits higher-ranked karaoke providers.
    #[must_use]
    pub fn should_arm_word_grace(&self) -> bool {
        self.has_syllable_hit() && !self.can_finalize_now(false)
    }

    /// Returns `true` when the optimal winner is settled and remaining in-flight tasks can be aborted.
    #[must_use]
    pub fn can_finalize_now(&self, word_grace_elapsed: bool) -> bool {
        let total = self.providers.len();
        if total == 0 || self.all_completed(total) {
            return true;
        }
        let Some(&(best_pos, best_tier, _, _)) = self.best.as_ref() else {
            return false;
        };
        self.can_finalize_tier(best_pos, best_tier, word_grace_elapsed)
    }

    /// Like [`Self::can_finalize_now`], but when `confidence_matters` is set (known track
    /// duration) and the current best is not [`LyricsMatchConfidence::Verified`], it keeps
    /// waiting while any provider is pending so a closer duration fit can still win.
    #[must_use]
    pub fn can_finalize_with_confidence(
        &self,
        word_grace_elapsed: bool,
        confidence_matters: bool,
    ) -> bool {
        let total = self.providers.len();
        if total == 0 || self.all_completed(total) {
            return true;
        }
        let Some(&(best_pos, best_tier, best_conf, _)) = self.best.as_ref() else {
            return false;
        };
        if confidence_matters && best_conf < LyricsMatchConfidence::Verified {
            return false;
        }
        self.can_finalize_tier(best_pos, best_tier, word_grace_elapsed)
    }

    fn can_finalize_tier(
        &self,
        best_pos: usize,
        best_tier: LyricsSyncTier,
        word_grace_elapsed: bool,
    ) -> bool {
        let total = self.providers.len();
        match best_tier {
            LyricsSyncTier::Syllable => {
                word_grace_elapsed
                    || !self.any_pending_in(0..best_pos, LyricsProvider::is_word_capable)
            }
            LyricsSyncTier::Word => !self.any_pending_in(0..total, LyricsProvider::is_word_capable),
            LyricsSyncTier::Line => {
                !self.any_pending_in(0..total, LyricsProvider::is_word_capable)
                    && !self.any_pending_in(0..best_pos, LyricsProvider::is_synced_capable)
            }
            LyricsSyncTier::Plain => false,
        }
    }

    /// Consumes the arbiter and returns the winning `(tier, value)`.
    #[must_use]
    pub fn into_best(self) -> Option<(LyricsSyncTier, T)> {
        self.best.map(|(_, tier, _, val)| (tier, val))
    }

    fn all_completed(&self, total: usize) -> bool {
        let full_mask = (1u32 << total) - 1;
        (self.completed_mask & full_mask) == full_mask
    }

    fn any_pending_in(
        &self,
        range: std::ops::Range<usize>,
        pred: fn(LyricsProvider) -> bool,
    ) -> bool {
        for pos in range {
            if (self.completed_mask & (1u32 << pos)) == 0 && pred(self.providers[pos]) {
                return true;
            }
        }
        false
    }
}

const LEGACY_ORDER_1: &str = "LRCLIB,NetEase,lrc mux";
const LEGACY_ORDER_2: &str = "NetEase,Kugou,QQ Music,LRCLIB,lrc mux";
const LEGACY_ORDER_3: &str = "AMLL TTML DB,NetEase,Kugou,QQ Music,LRCLIB,lrc mux";

fn default_provider_indices() -> Vec<u8> {
    #[allow(
        clippy::cast_possible_truncation,
        reason = "LYRICS_PROVIDER_COUNT is 19"
    )]
    let count = LYRICS_PROVIDER_COUNT as u8;
    (0..count).collect()
}

/// Parses a comma-separated lyrics provider preference string into 19 deduplicated provider indices (`0..19`).
#[must_use]
pub fn parse_provider_order(raw: Option<&str>) -> Vec<u8> {
    let Some(input) = raw else {
        return default_provider_indices();
    };
    if matches!(input, LEGACY_ORDER_1 | LEGACY_ORDER_2 | LEGACY_ORDER_3) {
        return default_provider_indices();
    }
    let mut seen_mask = 0u32;
    let mut order = Vec::with_capacity(LYRICS_PROVIDER_COUNT);
    if !input.is_empty() {
        for raw_token in input.split(',') {
            if let Some(idx) = match_provider_token(raw_token.trim()) {
                let bit = 1u32 << idx;
                if (seen_mask & bit) == 0 {
                    seen_mask |= bit;
                    order.push(idx);
                }
            }
        }
    }
    append_missing_providers(seen_mask, &mut order);
    order
}

fn match_provider_token(token: &str) -> Option<u8> {
    if token == "Kugou" {
        return Some(LyricsProvider::KuGou as u8);
    }
    LyricsProvider::NAMES
        .iter()
        .enumerate()
        .find(|&(_, &name)| name == token)
        .and_then(|(idx, _)| u8::try_from(idx).ok())
}

fn append_missing_providers(seen_mask: u32, order: &mut Vec<u8>) {
    #[allow(
        clippy::cast_possible_truncation,
        reason = "LYRICS_PROVIDER_COUNT is 19"
    )]
    let count = LYRICS_PROVIDER_COUNT as u8;
    for idx in 0..count {
        if (seen_mask & (1u32 << idx)) == 0 {
            order.push(idx);
        }
    }
}

/// Normalizes a provider preference string into ordered provider display names.
#[must_use]
pub fn normalize_provider_order(raw: Option<&str>) -> Vec<&'static str> {
    parse_provider_order(raw)
        .into_iter()
        .map(|idx| LyricsProvider::NAMES[usize::from(idx)])
        .collect()
}

/// Generates deduplicated `(track, artist)` search candidates for catalog queries.
#[must_use]
pub fn generate_search_candidates(track_name: &str, artist_name: &str) -> Vec<(String, String)> {
    let mut candidates: Vec<(String, String)> = Vec::new();
    let add = |candidates: &mut Vec<(String, String)>, t: &str, a: &str| {
        let clean_t = strip_title_extras(t, false);
        if clean_t.trim().is_empty() {
            return;
        }
        let mut clean_a = clean_artist_span(a);
        if is_generic_platform_name(clean_a) {
            clean_a = "";
        }
        let dup = candidates
            .iter()
            .any(|(ct, ca)| ct.eq_ignore_ascii_case(&clean_t) && ca.eq_ignore_ascii_case(clean_a));
        if !dup {
            candidates.push((clean_t, clean_a.to_owned()));
        }
    };

    add(&mut candidates, track_name, artist_name);
    let c_track = strip_title_extras(track_name, false);
    let c_artist = clean_artist_span(artist_name);
    add(&mut candidates, &c_track, c_artist);
    decompose_pipes(&c_track, &mut candidates, &add);
    decompose_dashes(track_name, &mut candidates, &add);
    if !c_track.is_empty() {
        add(&mut candidates, &c_track, "");
    }
    candidates
}

type CandidateAdder<'a> = &'a dyn Fn(&mut Vec<(String, String)>, &str, &str);

fn decompose_pipes(c_track: &str, candidates: &mut Vec<(String, String)>, add: CandidateAdder<'_>) {
    if !c_track.contains('|') {
        return;
    }
    let parts: Vec<&str> = c_track
        .split('|')
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .collect();
    if parts.len() == 2 {
        add(candidates, parts[1], parts[0]);
        add(candidates, parts[0], parts[1]);
    } else if parts.len() > 2 {
        add(candidates, parts[1], parts[0]);
        add(candidates, parts[0], parts[1]);
        let joined = parts[1..].join(" ");
        add(candidates, &joined, parts[0]);
    }
}

fn decompose_dashes(
    raw_track: &str,
    candidates: &mut Vec<(String, String)>,
    add: CandidateAdder<'_>,
) {
    const DASHES: [&str; 4] = [" - ", " – ", " — ", " // "];
    for dash in DASHES {
        let Some(idx) = raw_track.find(dash) else {
            continue;
        };
        if idx == 0 {
            continue;
        }
        let left = strip_title_extras(&raw_track[..idx], false);
        let right = strip_title_extras(&raw_track[idx + dash.len()..], false);
        if !left.trim().is_empty() && !right.trim().is_empty() {
            add(candidates, &right, &left);
            add(candidates, &left, &right);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn provider_order_handles_null_legacy_and_custom() {
        let def: Vec<u8> = (0..19).collect();
        assert_eq!(parse_provider_order(None), def);
        assert_eq!(parse_provider_order(Some(LEGACY_ORDER_1)), def);
        assert_eq!(parse_provider_order(Some(LEGACY_ORDER_2)), def);
        assert_eq!(parse_provider_order(Some(LEGACY_ORDER_3)), def);
        let norm = normalize_provider_order(Some("LyricsPlus, LRCLIB, unknown, Kugou, LRCLIB"));
        assert_eq!(norm[0], "LyricsPlus");
        assert_eq!(norm[1], "LRCLIB");
        assert_eq!(norm[2], "KuGou");
        assert_eq!(norm[3], "BiniLyrics");
        assert_eq!(norm.len(), 19);
        assert_eq!(norm[17], "NetEase");
        assert_eq!(norm[18], "QQ Music");
        assert_eq!(norm.last(), Some(&"QQ Music"));
    }

    #[test]
    fn qobuzify_preserves_existing_indices_and_can_be_prioritized() {
        assert_eq!(LyricsProvider::from_index(15), Some(LyricsProvider::Genius));
        assert_eq!(
            LyricsProvider::from_index(16),
            Some(LyricsProvider::Qobuzify)
        );
        assert_eq!(LyricsProvider::from_index(17), Some(LyricsProvider::NetEase));
        assert_eq!(LyricsProvider::from_index(18), Some(LyricsProvider::QqMusic));
        assert_eq!(LyricsProvider::from_index(19), None);
        assert!(LyricsProvider::Qobuzify.is_word_capable());
        let normalized = normalize_provider_order(Some("Qobuzify,LRCLIB,Qobuzify"));
        assert_eq!(&normalized[..3], &["Qobuzify", "LRCLIB", "BiniLyrics"]);
        assert_eq!(normalized.len(), 19);
        let old_order = LyricsProvider::NAMES[..16].join(",");
        assert_eq!(
            normalize_provider_order(Some(&old_order)),
            LyricsProvider::NAMES
        );
    }

    #[test]
    fn race_arbiter_waits_for_qobuzify_word_timing_before_accepting_line_fallback() {
        let mut arb =
            LyricsRaceArbiter::new(&[LyricsProvider::Lrclib as u8, LyricsProvider::Qobuzify as u8]);
        assert!(arb.record_outcome(0, Some((LyricsSyncTier::Line, "lrclib"))));
        assert!(!arb.can_finalize_now(false));
        assert!(arb.record_outcome(1, Some((LyricsSyncTier::Syllable, "qobuzify"))));
        assert!(arb.can_finalize_now(false));
        assert_eq!(
            arb.into_best(),
            Some((LyricsSyncTier::Syllable, "qobuzify"))
        );
    }

    #[test]
    fn race_arbiter_prefers_word_over_higher_ranked_line_and_breaks_ties_by_rank() {
        let order: Vec<u8> = (0..19).collect();
        let mut arb = LyricsRaceArbiter::new(&order);
        assert!(arb.record_outcome(13, Some((LyricsSyncTier::Line, "lrclib-line"))));
        assert!(!arb.can_finalize_now(false));
        assert!(arb.record_outcome(6, Some((LyricsSyncTier::Word, "lyricsplus-word"))));
        assert!(!arb.should_arm_word_grace());
        assert!(!arb.can_finalize_now(true));
        assert!(arb.record_outcome(1, Some((LyricsSyncTier::Word, "betterlyrics-word"))));
        assert!(!arb.record_outcome(0, None));
        for pos in 2..order.len() {
            if pos != 6 {
                assert!(!arb.record_outcome(pos, None));
            }
        }
        assert!(arb.can_finalize_now(false));
        assert_eq!(
            arb.into_best(),
            Some((LyricsSyncTier::Word, "betterlyrics-word"))
        );
    }

    #[test]
    fn race_arbiter_falls_back_to_highest_ranked_line_when_word_providers_miss() {
        let order = vec![
            LyricsProvider::BiniLyrics as u8,
            LyricsProvider::YouTubeMusic as u8,
            LyricsProvider::Lrclib as u8,
            LyricsProvider::Genius as u8,
        ];
        let mut arb = LyricsRaceArbiter::new(&order);
        assert!(arb.record_outcome(2, Some((LyricsSyncTier::Line, "lrclib"))));
        assert!(!arb.can_finalize_now(false));
        assert!(arb.record_outcome(1, Some((LyricsSyncTier::Line, "ytm"))));
        assert!(!arb.record_outcome(0, None));
        // Word provider (0) missed and rank 1 Line beat rank 2 Line -> finalizes without waiting for Genius (3)!
        assert!(arb.can_finalize_now(false));
        assert_eq!(arb.into_best(), Some((LyricsSyncTier::Line, "ytm")));
    }

    #[test]
    fn race_arbiter_waits_for_lower_ranked_syllables_even_after_word_grace() {
        let mut arb = LyricsRaceArbiter::new(&[
            LyricsProvider::BetterLyrics as u8,
            LyricsProvider::Qobuzify as u8,
        ]);
        assert!(arb.record_outcome(0, Some((LyricsSyncTier::Word, "word"))));
        assert!(arb.has_word_hit());
        assert!(!arb.has_syllable_hit());
        assert!(!arb.should_arm_word_grace());
        assert!(!arb.can_finalize_now(true));
        assert!(arb.record_outcome(1, Some((LyricsSyncTier::Syllable, "syllable"))));
        assert!(arb.has_syllable_hit());
        assert!(arb.can_finalize_now(false));
        assert_eq!(
            arb.into_best(),
            Some((LyricsSyncTier::Syllable, "syllable"))
        );
    }

    #[test]
    fn race_arbiter_breaks_syllable_ties_by_provider_order_and_falls_back_to_words() {
        let order = [
            LyricsProvider::BiniLyrics as u8,
            LyricsProvider::Qobuzify as u8,
        ];
        let mut arb = LyricsRaceArbiter::new(&order);
        assert!(arb.record_outcome(1, Some((LyricsSyncTier::Syllable, "second"))));
        assert!(arb.should_arm_word_grace());
        assert!(!arb.can_finalize_now(false));
        assert!(arb.can_finalize_now(true));
        assert!(arb.record_outcome(0, Some((LyricsSyncTier::Syllable, "first"))));
        assert_eq!(arb.into_best(), Some((LyricsSyncTier::Syllable, "first")));

        let mut fallback = LyricsRaceArbiter::new(&order);
        assert!(fallback.record_outcome(0, Some((LyricsSyncTier::Word, "word"))));
        assert!(!fallback.record_outcome(1, None));
        assert!(fallback.can_finalize_now(false));
        assert_eq!(fallback.into_best(), Some((LyricsSyncTier::Word, "word")));
    }

    #[test]
    fn match_confidence_grades_span_fit_against_duration() {
        use crate::lyrics::parser::{LyricFormatKind, parse_lyrics};
        let timed = |lrc: &str| {
            parse_lyrics(lrc.as_bytes(), false, LyricFormatKind::Lrc).expect("lrc parses")
        };
        let near_end = timed("[05:00.00]end");
        assert_eq!(
            candidate_match_confidence(&near_end, 300),
            Some(LyricsMatchConfidence::Exact)
        );
        assert_eq!(
            candidate_match_confidence(&near_end, 0),
            Some(LyricsMatchConfidence::Unverified)
        );
        let verified = timed("[04:40.00]end");
        assert_eq!(
            candidate_match_confidence(&verified, 300),
            Some(LyricsMatchConfidence::Verified)
        );
        let loose = timed("[04:10.00]end");
        assert_eq!(
            candidate_match_confidence(&loose, 300),
            Some(LyricsMatchConfidence::Partial)
        );
        let short = timed("[03:00.00]end");
        assert_eq!(
            candidate_match_confidence(&short, 300),
            Some(LyricsMatchConfidence::Unfit)
        );
        assert!(LyricsMatchConfidence::Unfit < LyricsMatchConfidence::Unverified);
        assert!(LyricsMatchConfidence::Unverified < LyricsMatchConfidence::Partial);
        assert!(LyricsMatchConfidence::Partial < LyricsMatchConfidence::Verified);
        assert!(LyricsMatchConfidence::Verified < LyricsMatchConfidence::Exact);
    }

    #[test]
    fn race_arbiter_ranks_verified_line_above_unfit_syllable_and_waits() {
        let order = [LyricsProvider::Qobuzify as u8, LyricsProvider::Lrclib as u8];
        let mut arb = LyricsRaceArbiter::new(&order);
        assert!(arb.record_graded_outcome(
            0,
            LyricsMatchConfidence::Unfit,
            Some((LyricsSyncTier::Syllable, "qobuzify-unfit")),
        ));
        assert_eq!(arb.best_confidence(), Some(LyricsMatchConfidence::Unfit));
        assert!(!arb.can_finalize_with_confidence(true, true));
        assert!(arb.record_graded_outcome(
            1,
            LyricsMatchConfidence::Verified,
            Some((LyricsSyncTier::Line, "lrclib-verified")),
        ));
        assert_eq!(
            arb.best_ref().map(|(tier, entry)| (tier, *entry)),
            Some((LyricsSyncTier::Line, "lrclib-verified"))
        );
        assert!(arb.can_finalize_with_confidence(false, true));
        assert_eq!(
            arb.into_best(),
            Some((LyricsSyncTier::Line, "lrclib-verified"))
        );
    }

    #[test]
    fn search_candidates_decompose_pipe_and_dash() {
        let cands = generate_search_candidates("Artist | Track Name (Official Video)", "YouTube");
        assert!(
            cands
                .iter()
                .any(|(t, a)| t == "Track Name" && a == "Artist")
        );
        assert!(
            cands
                .iter()
                .any(|(t, a)| t == "Artist" && a == "Track Name")
        );
    }
}
