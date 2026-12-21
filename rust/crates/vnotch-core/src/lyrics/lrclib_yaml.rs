//! Parser for the word-synced `lyricsfile` YAML payload returned by LRCLIB.
//!
//! LRCLIB records with `hasWordSync: true` carry a small YAML document:
//!
//! ```text
//! version: '1.0'
//! metadata:
//!   title: highs and lows
//!   ...
//! lines:
//! - text: Highs and lows
//!   start_ms: 13770
//!   end_ms: 15036
//!   words:
//!   - text: 'Highs '
//!     start_ms: 13770
//!   - text: lows
//!     start_ms: 14500
//! ```
//!
//! The `syncedLyrics` LRC of such records can be stale or mismatched, so the
//! word-synced lines are preferred when they parse cleanly.

use super::parser::{MAX_LYRICS_INPUT_BYTES, ParsedLyricLine, ParsedLyricWord, ParsedLyrics};

const TICKS_PER_MS: i64 = 10_000;
const MAX_TICKS: i64 = 864_000_000_000;
const MAX_LINE_CHARS: usize = 4096;

struct RawWord {
    text: String,
    start_ms: i64,
}

struct RawLine {
    text: String,
    start_ms: i64,
    end_ms: i64,
    words: Vec<RawWord>,
}

impl RawLine {
    const fn new() -> Self {
        Self {
            text: String::new(),
            start_ms: -1,
            end_ms: -1,
            words: Vec::new(),
        }
    }
}

/// Parses an LRCLIB `lyricsfile` YAML payload into [`ParsedLyrics`] with word timings.
///
/// Returns `None` when the payload has no usable timed lines.
#[must_use]
pub fn parse_lrclib_lyricsfile(yaml: &str) -> Option<ParsedLyrics> {
    if yaml.is_empty() || yaml.len() > MAX_LYRICS_INPUT_BYTES {
        return None;
    }
    let raw_lines = collect_lines(yaml);
    if raw_lines.is_empty() {
        return None;
    }
    build_parsed(&raw_lines)
}

fn collect_lines(yaml: &str) -> Vec<RawLine> {
    let mut out: Vec<RawLine> = Vec::new();
    let mut in_lines = false;
    let mut item_indent: Option<usize> = None;
    let mut in_words = false;
    let mut word_indent: Option<usize> = None;

    for raw in yaml.lines() {
        let line = raw.trim_end_matches('\r');
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with('#') {
            continue;
        }
        let indent = line.len() - line.trim_start().len();
        if !in_lines {
            if trimmed.starts_with("lines:") {
                in_lines = true;
            }
            continue;
        }
        if trimmed == "-" || trimmed.starts_with("- ") {
            let rest = trimmed.strip_prefix("- ").map_or("", str::trim);
            let new_line = item_indent.is_none_or(|i| indent <= i);
            if new_line {
                item_indent = Some(indent);
                in_words = false;
                word_indent = None;
                out.push(RawLine::new());
                if !rest.is_empty()
                    && let Some(cur) = out.last_mut()
                {
                    apply_line_kv(rest, cur);
                }
            } else if in_words && let Some(cur) = out.last_mut() {
                let mut word = RawWord {
                    text: String::new(),
                    start_ms: -1,
                };
                apply_word_kv(rest, &mut word);
                cur.words.push(word);
            }
            continue;
        }
        let Some((key, _)) = trimmed.split_once(':') else {
            continue;
        };
        let key = key.trim();
        let in_word_props = in_words && word_indent.is_some_and(|w| indent > w);
        if in_word_props {
            if let Some(word) = out.last_mut().and_then(|l| l.words.last_mut()) {
                apply_word_kv(trimmed, word);
            }
            continue;
        }
        if key == "words" {
            in_words = true;
            word_indent = Some(indent);
            continue;
        }
        if let Some(cur) = out.last_mut() {
            apply_line_kv(trimmed, cur);
        }
    }
    out
}

fn apply_line_kv(kv: &str, line: &mut RawLine) {
    let Some((key, value)) = kv.split_once(':') else {
        return;
    };
    match key.trim() {
        "text" => line.text = parse_scalar(value),
        "start_ms" => line.start_ms = parse_ms(value),
        "end_ms" => line.end_ms = parse_ms(value),
        _ => {}
    }
}

fn apply_word_kv(kv: &str, word: &mut RawWord) {
    let Some((key, value)) = kv.split_once(':') else {
        return;
    };
    match key.trim() {
        "text" => word.text = parse_scalar(value),
        "start_ms" => word.start_ms = parse_ms(value),
        _ => {}
    }
}

fn parse_ms(value: &str) -> i64 {
    let t = value.trim().trim_matches('\'').trim_matches('"');
    t.parse::<i64>().unwrap_or(-1)
}

fn parse_scalar(value: &str) -> String {
    let v = value.trim();
    if let Some(inner) = v.strip_prefix('\'') {
        let mut out = String::new();
        let mut chars = inner.chars().peekable();
        while let Some(c) = chars.next() {
            if c == '\'' {
                if chars.peek() == Some(&'\'') {
                    out.push('\'');
                    chars.next();
                } else {
                    break;
                }
            } else {
                out.push(c);
            }
        }
        return out;
    }
    if let Some(inner) = v.strip_prefix('"') {
        let mut out = String::new();
        let mut chars = inner.chars();
        while let Some(c) = chars.next() {
            match c {
                '"' => break,
                '\\' => match chars.next() {
                    Some('n') => out.push('\n'),
                    Some('t') => out.push('\t'),
                    Some('r') => out.push('\r'),
                    Some('"') => out.push('"'),
                    Some('\\') => out.push('\\'),
                    Some(other) => out.push(other),
                    None => {}
                },
                other => out.push(other),
            }
        }
        return out;
    }
    v.to_owned()
}

fn to_ticks_ms(ms: i64) -> i64 {
    ms.clamp(0, MAX_TICKS / TICKS_PER_MS) * TICKS_PER_MS
}

fn build_parsed(raw_lines: &[RawLine]) -> Option<ParsedLyrics> {
    let mut parsed = ParsedLyrics::default();
    for raw in raw_lines {
        let words: Vec<(String, i64)> = raw
            .words
            .iter()
            .filter(|w| w.start_ms >= 0 && !w.text.is_empty())
            .map(|w| (w.text.clone(), to_ticks_ms(w.start_ms)))
            .collect();
        let line_ms = (raw.start_ms >= 0).then_some(raw.start_ms);
        let first_word_ms = words.first().map(|(_, s)| *s / TICKS_PER_MS);
        let start_ms = match (line_ms, first_word_ms) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (a, b) => a.or(b),
        };
        let Some(start_ms) = start_ms else {
            continue;
        };
        let start_ticks = to_ticks_ms(start_ms);
        let text = raw.text.trim_end_matches(['\r', '\n']).to_owned();
        let word_concat: String = words.iter().map(|(t, _)| t.as_str()).collect();
        let label = if text.trim().is_empty() {
            if word_concat.trim().is_empty() {
                continue;
            }
            word_concat.clone()
        } else if !words.is_empty() && word_concat.trim() == text.trim() {
            word_concat.clone()
        } else {
            text
        };
        if label.trim().is_empty() || label.chars().count() > MAX_LINE_CHARS {
            continue;
        }
        let line_end = (raw.end_ms >= 0)
            .then(|| to_ticks_ms(raw.end_ms))
            .filter(|&e| e > start_ticks);
        let spans = if words.is_empty() || label != word_concat {
            Vec::new()
        } else {
            build_word_spans(&label, &words, start_ticks, line_end)
        };
        let text_offset = u32::try_from(parsed.text.len()).ok()?;
        let text_len = u32::try_from(label.len()).ok()?;
        let word_offset = u32::try_from(parsed.words.len()).ok()?;
        let word_count = u32::try_from(spans.len()).ok()?;
        parsed.lines.push(ParsedLyricLine {
            start_ticks,
            utf8_offset: text_offset,
            utf8_len: text_len,
            word_offset,
            word_count,
        });
        parsed.text.push_str(&label);
        parsed.words.extend(spans);
    }
    if parsed.lines.is_empty() {
        return None;
    }
    parsed.lines.sort_by_key(|l| l.start_ticks);
    Some(parsed)
}

fn build_word_spans(
    label: &str,
    words: &[(String, i64)],
    start_ticks: i64,
    line_end: Option<i64>,
) -> Vec<ParsedLyricWord> {
    let mut spans = Vec::with_capacity(words.len());
    let mut offset = 0u32;
    let mut prev_start = start_ticks;
    for (idx, (wt, wstart)) in words.iter().enumerate() {
        let wstart = (*wstart).max(prev_start);
        let Ok(len) = u32::try_from(wt.len()) else {
            return Vec::new();
        };
        if len == 0 {
            return Vec::new();
        }
        let next_start = words.get(idx + 1).map(|(_, s)| *s).unwrap_or(-1);
        let end = if next_start >= 0 {
            next_start.max(wstart)
        } else if let Some(e) = line_end {
            e.max(wstart)
        } else {
            wstart
        };
        spans.push(ParsedLyricWord {
            start_ticks: wstart,
            end_ticks: end,
            utf8_offset: offset,
            utf8_len: len,
        });
        offset = offset.saturating_add(len);
        prev_start = wstart;
    }
    if offset as usize != label.len() {
        return Vec::new();
    }
    spans
}

#[cfg(test)]
mod tests {
    use super::*;

    const SAMPLE: &str = "version: '1.0'\nmetadata:\n  title: highs and lows\n  artist: ye\n  duration_ms: 112000\nlines:\n- text: Highs and lows\n  start_ms: 13770\n  end_ms: 15036\n  words:\n  - text: 'Highs '\n    start_ms: 13770\n  - text: 'and '\n    start_ms: 14180\n  - text: lows\n    start_ms: 14500\n- text: '''Til you''re bigger than the program'\n  start_ms: 33620\n  end_ms: 35335\n  words:\n  - text: '''Til '\n    start_ms: 33620\n  - text: 'you''re '\n    start_ms: 33726\n  - text: 'bigger '\n    start_ms: 33880\n  - text: 'than '\n    start_ms: 34000\n  - text: 'the '\n    start_ms: 34200\n  - text: program\n    start_ms: 34400\n";

    #[test]
    fn parses_word_synced_lines_and_quotes() {
        let parsed = parse_lrclib_lyricsfile(SAMPLE).expect("parse");
        assert_eq!(parsed.lines.len(), 2);
        let first = parsed.lines[0];
        assert_eq!(first.start_ticks, 137_700_000);
        assert_eq!(parsed.line_text(&first), "Highs and lows");
        let words = parsed.line_words(&first);
        assert_eq!(words.len(), 3);
        assert_eq!(
            &parsed.text[words[0].utf8_offset as usize
                ..(words[0].utf8_offset + words[0].utf8_len) as usize],
            "Highs "
        );
        assert_eq!(words[2].start_ticks, 145_000_000);
        assert_eq!(words[2].end_ticks, 150_360_000);
        let second = parsed.lines[1];
        assert_eq!(
            parsed.line_text(&second),
            "'Til you're bigger than the program"
        );
        assert_eq!(parsed.lines[1].word_count, 6);
        assert_eq!(parsed.line_words(&second).len(), 6);
    }

    #[test]
    fn rejects_payload_without_timed_lines() {
        assert!(parse_lrclib_lyricsfile("version: '1.0'\nmetadata:\n  title: x\n").is_none());
        assert!(parse_lrclib_lyricsfile("").is_none());
    }
}
