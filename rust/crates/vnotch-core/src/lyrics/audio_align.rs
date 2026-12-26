//! Audio matching between playing audio and a studio reference track.
//!
//! Extracts log band-energy envelopes and searches for a global time mapping
//! `reference_time = speed * captured_time + shift_sec`. Correlation is done on
//! z-scored band features, with coarse-to-fine shift and speed search plus
//! confidence gates.

use std::f64::consts::TAU;

use crate::audio::dsp::{ComplexF32, fft_forward};

/// Sample rate used for band-energy analysis.
pub const TARGET_SAMPLE_RATE: u32 = 8_000;
/// Analysis hop in samples (`10 ms` at [`TARGET_SAMPLE_RATE`]).
pub const HOP_SAMPLES: usize = 80;
/// FFT window length in samples (`32 ms`).
pub const FFT_SIZE: usize = 256;
/// Number of logarithmic frequency bands.
pub const BAND_COUNT: usize = 16;
/// Hop between analysis frames in milliseconds.
pub const HOP_MS: u32 = 10;

const MIN_FREQ_HZ: f64 = 60.0;
const MAX_FREQ_HZ: f64 = 3_800.0;
const MIN_SPEED: f64 = 0.99;
const MAX_SPEED: f64 = 1.01;
const WINDOW_FRAMES: usize = 400; // 4 s at 10 ms per frame
const WINDOW_STARTS_SEC: [usize; 5] = [0, 6, 12, 18, 24];
const MIN_WINDOWS_MATCHED: usize = 2;
const MIN_MEAN_CORRELATION: f32 = 0.40;
const MIN_WINDOW_CORRELATION: f32 = 0.25;
const MIN_PEAK_MARGIN: f32 = 0.05;

/// Band-energy envelope frames for one audio signal.
#[derive(Debug, Clone, Default)]
pub struct BandFeatures {
    /// One 16-band log-energy vector per `hop_ms` frame.
    pub frames: Vec<[f32; BAND_COUNT]>,
    /// Time step between frames in milliseconds.
    pub hop_ms: u32,
}

impl BandFeatures {
    /// Duration covered by these frames in seconds.
    #[must_use]
    pub fn duration_secs(&self) -> f64 {
        if self.hop_ms == 0 {
            return 0.0;
        }
        self.frames.len() as f64 * f64::from(self.hop_ms) / 1000.0
    }
}

/// Result of matching captured audio against a reference track.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AlignmentMatch {
    /// Reference time advances this many seconds per captured second.
    pub speed: f64,
    /// Reference time at the start of the captured signal, in seconds.
    pub shift_sec: f64,
    /// Mean correlation across matched windows (`0.0..=1.0`).
    pub confidence: f32,
    /// Number of windows whose correlation passed the per-window gate.
    pub windows_matched: usize,
}

impl AlignmentMatch {
    /// Maps a video playback position to the studio reference timeline.
    #[must_use]
    pub fn studio_time(&self, video_pos_sec: f64, playback_start_sec: f64) -> f64 {
        self.speed * (video_pos_sec - playback_start_sec) + self.shift_sec
    }
}

/// Resamples mono audio to [`TARGET_SAMPLE_RATE`] with linear interpolation.
#[must_use]
pub fn resample_mono(samples: &[f32], sample_rate: u32) -> Vec<f32> {
    if sample_rate == TARGET_SAMPLE_RATE || sample_rate == 0 || samples.is_empty() {
        return samples.to_vec();
    }
    let out_len = (samples.len() as u64 * u64::from(TARGET_SAMPLE_RATE) / u64::from(sample_rate))
        .try_into()
        .unwrap_or(0usize);
    let mut out = Vec::with_capacity(out_len);
    let step = f64::from(sample_rate) / f64::from(TARGET_SAMPLE_RATE);
    for i in 0..out_len {
        let pos = i as f64 * step;
        let idx = pos.floor() as usize;
        let frac = (pos - idx as f64) as f32;
        let a = samples.get(idx).copied().unwrap_or(0.0);
        let b = samples.get(idx + 1).copied().unwrap_or(a);
        out.push(a + (b - a) * frac);
    }
    out
}

/// Extracts z-scored log band-energy features from mono PCM samples.
#[must_use]
pub fn extract_band_features(samples: &[f32], sample_rate: u32) -> BandFeatures {
    let mono = resample_mono(samples, sample_rate);
    extract_band_features_8k(&mono)
}

fn extract_band_features_8k(samples: &[f32]) -> BandFeatures {
    if samples.len() < FFT_SIZE {
        return BandFeatures {
            frames: Vec::new(),
            hop_ms: HOP_MS,
        };
    }
    let bands = band_bins();
    let window = hann_window(FFT_SIZE);
    let frame_count = (samples.len() - FFT_SIZE) / HOP_SAMPLES + 1;
    let mut frames = Vec::with_capacity(frame_count);
    let mut fft = vec![ComplexF32 { x: 0.0, y: 0.0 }; FFT_SIZE];
    for frame_idx in 0..frame_count {
        let start = frame_idx * HOP_SAMPLES;
        for (i, bin) in fft.iter_mut().enumerate() {
            *bin = ComplexF32 {
                x: samples[start + i] * window[i],
                y: 0.0,
            };
        }
        if fft_forward(&mut fft).is_err() {
            continue;
        }
        let mut energy = [0.0_f32; BAND_COUNT];
        for (band, &(lo, hi)) in energy.iter_mut().zip(bands.iter()) {
            let mut sum = 0.0_f64;
            for bin in &fft[lo..hi] {
                let mag2 = f64::from(bin.x) * f64::from(bin.x)
                    + f64::from(bin.y) * f64::from(bin.y);
                sum += mag2;
            }
            // Log compression keeps quiet bands useful and limits loud-peak dominance.
            *band = (1.0 + sum * 1.0e6).ln() as f32;
        }
        frames.push(energy);
    }
    zscore_columns(&mut frames);
    BandFeatures {
        frames,
        hop_ms: HOP_MS,
    }
}

fn band_bins() -> [(usize, usize); BAND_COUNT] {
    let mut bins = [(0usize, 0usize); BAND_COUNT];
    let bin_hz = f64::from(TARGET_SAMPLE_RATE) / FFT_SIZE as f64;
    let ratio = MAX_FREQ_HZ / MIN_FREQ_HZ;
    let nyquist_bin = FFT_SIZE / 2;
    for (i, slot) in bins.iter_mut().enumerate() {
        let lo_hz = MIN_FREQ_HZ * ratio.powf(i as f64 / BAND_COUNT as f64);
        let hi_hz = MIN_FREQ_HZ * ratio.powf((i + 1) as f64 / BAND_COUNT as f64);
        let lo = ((lo_hz / bin_hz).floor() as usize).clamp(1, nyquist_bin - 1);
        let hi = ((hi_hz / bin_hz).ceil() as usize).clamp(lo + 1, nyquist_bin);
        *slot = (lo, hi);
    }
    bins
}

fn hann_window(len: usize) -> Vec<f32> {
    (0..len)
        .map(|i| {
            let phase = TAU * i as f64 / (len.saturating_sub(1).max(1)) as f64;
            (0.5 - 0.5 * phase.cos()) as f32
        })
        .collect()
}

fn zscore_columns(frames: &mut [[f32; BAND_COUNT]]) {
    if frames.is_empty() {
        return;
    }
    let n = frames.len() as f64;
    for band in 0..BAND_COUNT {
        let mean = frames.iter().map(|f| f64::from(f[band])).sum::<f64>() / n;
        let var = frames
            .iter()
            .map(|f| {
                let d = f64::from(f[band]) - mean;
                d * d
            })
            .sum::<f64>()
            / n;
        let std = var.sqrt();
        if std > 1.0e-4 {
            let inv = (1.0 / std) as f32;
            let mean_f = mean as f32;
            for frame in frames.iter_mut() {
                frame[band] = (frame[band] - mean_f) * inv;
            }
        } else {
            for frame in frames.iter_mut() {
                frame[band] = 0.0;
            }
        }
    }
}

/// Searches for the best global mapping from captured time to reference time.
///
/// Returns `None` when the signals are too short, the reference is unrelated,
/// the match is weak, or the speed is outside the allowed range.
#[must_use]
pub fn align_audio_features(
    captured: &BandFeatures,
    reference: &BandFeatures,
) -> Option<AlignmentMatch> {
    if captured.hop_ms == 0
        || captured.hop_ms != reference.hop_ms
        || captured.frames.len() < 100
        || reference.frames.len() < 100
    {
        return None;
    }
    let hop_sec = f64::from(captured.hop_ms) / 1000.0;
    // A capture inside a long or fan-made edit can land anywhere in the
    // reference track, so search every positive offset that fits inside the
    // reference. Negative shifts only need to cover the captured pre-roll.
    let coarse_shift_step = 20isize;
    let max_shift_frames =
        (reference.frames.len() as isize / coarse_shift_step) * coarse_shift_step;
    let min_shift_frames =
        -((captured.frames.len() as isize / coarse_shift_step) * coarse_shift_step);

    // Coarse grid: 200 ms hop, 200 ms shift step, 0.5% speed step.
    let coarse_windows = prepare_windows(captured, 20);
    if coarse_windows.len() < MIN_WINDOWS_MATCHED {
        return None;
    }
    let coarse_speeds = [0.99, 0.995, 1.0, 1.005, 1.01];
    let mut best_coarse = (f32::NEG_INFINITY, 1.0_f64, 0isize);
    // Keep the best score for each coarse shift so the peak margin check does
    // not need a second full scan over the reference track.
    let mut coarse_best_by_shift: Vec<(isize, f32)> = Vec::new();
    let mut shift = min_shift_frames;
    while shift <= max_shift_frames {
        let mut best_for_shift = f32::NEG_INFINITY;
        for &speed in &coarse_speeds {
            let score = score_windows(
                &coarse_windows,
                captured,
                reference,
                speed,
                shift as f64,
            );
            if let Some(avg) = score {
                if avg > best_for_shift {
                    best_for_shift = avg;
                }
                if avg > best_coarse.0 {
                    best_coarse = (avg, speed, shift);
                }
            }
        }
        coarse_best_by_shift.push((shift, best_for_shift));
        shift += coarse_shift_step;
    }
    if !best_coarse.0.is_finite() {
        return None;
    }

    // Margin check: the winning coarse peak must beat peaks at least 1 s away.
    let exclude_frames = (1.0 / hop_sec).round() as isize;
    let mut best_outside = f32::NEG_INFINITY;
    for &(out_shift, score) in &coarse_best_by_shift {
        if (out_shift - best_coarse.2).abs() >= exclude_frames && score > best_outside {
            best_outside = score;
        }
    }
    let coarse_margin = best_coarse.0 - best_outside;
    if coarse_margin < MIN_PEAK_MARGIN {
        return None;
    }

    // Refine on the full 10 ms hop with fine windows.
    let fine_windows = prepare_windows(captured, 1);
    if fine_windows.len() < MIN_WINDOWS_MATCHED {
        return None;
    }
    let mut best_speed = best_coarse.1;
    let mut best_shift = best_coarse.2 as f64;
    let mut best_score = score_windows(&fine_windows, captured, reference, best_speed, best_shift)
        .unwrap_or(f32::NEG_INFINITY);
    for step in -10..=10 {
        let speed = (best_coarse.1 + f64::from(step) * 0.0005).clamp(MIN_SPEED, MAX_SPEED);
        for offset in (-30..=30).step_by(2) {
            let shift = best_coarse.2 as f64 + f64::from(offset);
            if let Some(avg) = score_windows(&fine_windows, captured, reference, speed, shift)
                && avg > best_score
            {
                best_score = avg;
                best_speed = speed;
                best_shift = shift;
            }
        }
    }
    // Final 10 ms shift polish around the refined speed.
    let center_shift = best_shift;
    for offset in -4..=4 {
        let shift = center_shift + f64::from(offset);
        if let Some(avg) = score_windows(&fine_windows, captured, reference, best_speed, shift)
            && avg > best_score
        {
            best_score = avg;
            best_shift = shift;
        }
    }

    if !(MIN_SPEED..=MAX_SPEED).contains(&best_speed) {
        return None;
    }
    let window_corrs = per_window_correlations(
        &fine_windows,
        captured,
        reference,
        best_speed,
        best_shift,
    );
    if window_corrs.is_empty() {
        return None;
    }
    let matched = window_corrs
        .iter()
        .filter(|&&c| c >= MIN_WINDOW_CORRELATION)
        .count();
    let mean = window_corrs.iter().sum::<f32>() / window_corrs.len() as f32;
    if matched < MIN_WINDOWS_MATCHED || mean < MIN_MEAN_CORRELATION {
        return None;
    }
    Some(AlignmentMatch {
        speed: best_speed,
        shift_sec: best_shift * hop_sec,
        confidence: mean,
        windows_matched: matched,
    })
}

struct PreparedWindow<'a> {
    start: usize,
    count: usize,
    step: usize,
    sum_a: f64,
    sum_aa: f64,
    n: f64,
    frames: &'a [[f32; BAND_COUNT]],
}

fn prepare_windows(captured: &BandFeatures, step: usize) -> Vec<PreparedWindow<'_>> {
    let mut out = Vec::new();
    let count = (WINDOW_FRAMES - 1) / step + 1;
    for &start_sec in &WINDOW_STARTS_SEC {
        let start = start_sec * (1000 / HOP_MS as usize);
        let last = start + (count - 1) * step;
        if last >= captured.frames.len() {
            continue;
        }
        let mut sum_a = 0.0_f64;
        let mut sum_aa = 0.0_f64;
        for i in 0..count {
            let frame = &captured.frames[start + i * step];
            for &v in frame {
                let v = f64::from(v);
                sum_a += v;
                sum_aa += v * v;
            }
        }
        out.push(PreparedWindow {
            start,
            count,
            step,
            sum_a,
            sum_aa,
            n: (count * BAND_COUNT) as f64,
            frames: &captured.frames,
        });
    }
    out
}

fn score_windows(
    windows: &[PreparedWindow<'_>],
    captured: &BandFeatures,
    reference: &BandFeatures,
    speed: f64,
    shift_frames: f64,
) -> Option<f32> {
    let mut sum = 0.0_f32;
    let mut count = 0usize;
    for window in windows {
        if let Some(corr) = window_correlation(window, reference, speed, shift_frames) {
            sum += corr;
            count += 1;
        }
    }
    if count < MIN_WINDOWS_MATCHED {
        return None;
    }
    let _ = captured;
    Some(sum / count as f32)
}

fn per_window_correlations(
    windows: &[PreparedWindow<'_>],
    captured: &BandFeatures,
    reference: &BandFeatures,
    speed: f64,
    shift_frames: f64,
) -> Vec<f32> {
    let _ = captured;
    windows
        .iter()
        .filter_map(|w| window_correlation(w, reference, speed, shift_frames))
        .collect()
}

fn window_correlation(
    window: &PreparedWindow<'_>,
    reference: &BandFeatures,
    speed: f64,
    shift_frames: f64,
) -> Option<f32> {
    let ref_len = reference.frames.len() as isize;
    let first_ref = rounded_ref_frame(window.start, speed, shift_frames);
    let last_cap = window.start + (window.count - 1) * window.step;
    let last_ref = rounded_ref_frame(last_cap, speed, shift_frames);
    if first_ref < 0 || last_ref >= ref_len {
        return None;
    }
    let mut sum_b = 0.0_f64;
    let mut sum_bb = 0.0_f64;
    let mut sum_ab = 0.0_f64;
    for i in 0..window.count {
        let cap_frame = window.start + i * window.step;
        let ref_frame = rounded_ref_frame(cap_frame, speed, shift_frames);
        if ref_frame < 0 || ref_frame >= ref_len {
            return None;
        }
        let a = window.frames[cap_frame];
        let b = reference.frames[ref_frame as usize];
        for k in 0..BAND_COUNT {
            let av = f64::from(a[k]);
            let bv = f64::from(b[k]);
            sum_b += bv;
            sum_bb += bv * bv;
            sum_ab += av * bv;
        }
    }
    let var_a = window.n * window.sum_aa - window.sum_a * window.sum_a;
    let var_b = window.n * sum_bb - sum_b * sum_b;
    let eps = window.n * 1.0e-6;
    if var_a <= eps || var_b <= eps {
        return Some(0.0);
    }
    let cov = window.n * sum_ab - window.sum_a * sum_b;
    let corr = cov / (var_a.sqrt() * var_b.sqrt());
    Some(corr.clamp(-1.0, 1.0) as f32)
}

fn rounded_ref_frame(cap_frame: usize, speed: f64, shift_frames: f64) -> isize {
    (speed * cap_frame as f64 + shift_frames).round() as isize
}

#[cfg(test)]
mod tests {
    use std::f64::consts::TAU;

    use super::*;

    fn synth_signal(seconds: f64, seed: u32) -> Vec<f32> {
        let n = (seconds * f64::from(TARGET_SAMPLE_RATE)) as usize;
        let mut out = vec![0.0_f32; n];
        let ratio = MAX_FREQ_HZ / MIN_FREQ_HZ;
        for band in 0..BAND_COUNT {
            let freq = MIN_FREQ_HZ * ratio.powf((band as f64 + 0.5) / BAND_COUNT as f64);
            let seed_f = f64::from(seed) + band as f64 * 0.37;
            let f1 = 0.11 + 0.013 * band as f64 + 0.001 * seed_f;
            let f2 = 0.29 + 0.017 * band as f64 + 0.002 * seed_f;
            let p1 = seed_f * 1.7;
            let p2 = seed_f * 0.9;
            let amp = 0.05_f32;
            for (i, slot) in out.iter_mut().enumerate() {
                let t = i as f64 / f64::from(TARGET_SAMPLE_RATE);
                let env = 0.35
                    + 0.35 * (TAU * f1 * t + p1).sin().powi(2)
                    + 0.30 * (TAU * f2 * t + p2).sin().powi(2);
                let sample = (TAU * freq * t + p1).sin() * env * f64::from(amp);
                *slot += sample as f32;
            }
        }
        out
    }

    fn reference_audio() -> Vec<f32> {
        synth_signal(48.0, 3)
    }

    fn make_capture(reference: &[f32], speed: f64, shift: f64, seconds: f64) -> Vec<f32> {
        let n = (seconds * f64::from(TARGET_SAMPLE_RATE)) as usize;
        let mut out = Vec::with_capacity(n);
        let max_idx = reference.len().saturating_sub(2);
        for i in 0..n {
            let t = i as f64 / f64::from(TARGET_SAMPLE_RATE);
            let rt = speed * t + shift;
            let pos = rt * f64::from(TARGET_SAMPLE_RATE);
            let idx = pos.floor();
            if idx < 0.0 || idx as usize >= max_idx {
                out.push(0.0);
                continue;
            }
            let idx = idx as usize;
            let frac = (pos - idx as f64) as f32;
            let a = reference[idx];
            let b = reference[idx + 1];
            let clean = a + (b - a) * frac;
            let noise = 0.004 * (TAU * 1_173.0 * t).sin() as f32;
            out.push(clean + noise);
        }
        out
    }

    #[test]
    fn aligns_intro_shift_and_small_speed_change() {
        let reference = reference_audio();
        let reference_features = extract_band_features(&reference, TARGET_SAMPLE_RATE);
        let captured = make_capture(&reference, 1.004, 12.3, 24.0);
        let captured_features = extract_band_features(&captured, TARGET_SAMPLE_RATE);
        let hit = align_audio_features(&captured_features, &reference_features)
            .expect("expected alignment for shifted and slightly sped-up capture");
        assert!(
            (hit.speed - 1.004).abs() < 0.002,
            "speed was {}",
            hit.speed
        );
        assert!(
            (hit.shift_sec - 12.3).abs() < 0.12,
            "shift was {}",
            hit.shift_sec
        );
        assert!(hit.confidence >= 0.40, "confidence {}", hit.confidence);
        assert!(hit.windows_matched >= 2);
    }

    #[test]
    fn aligns_plain_intro_shift() {
        let reference = reference_audio();
        let reference_features = extract_band_features(&reference, TARGET_SAMPLE_RATE);
        let captured = make_capture(&reference, 1.0, 8.5, 24.0);
        let captured_features = extract_band_features(&captured, TARGET_SAMPLE_RATE);
        let hit = align_audio_features(&captured_features, &reference_features)
            .expect("expected alignment for shifted capture");
        assert!((hit.speed - 1.0).abs() < 0.001, "speed was {}", hit.speed);
        assert!(
            (hit.shift_sec - 8.5).abs() < 0.08,
            "shift was {}",
            hit.shift_sec
        );
    }

    #[test]
    fn aligns_short_capture_after_intro_preroll() {
        let reference = reference_audio();
        let reference_features = extract_band_features(&reference, TARGET_SAMPLE_RATE);
        // First 1.76 s is silence before the studio reference starts.
        let captured = make_capture(&reference, 1.0, -1.76, 17.0);
        let captured_features = extract_band_features(&captured, TARGET_SAMPLE_RATE);
        let hit = align_audio_features(&captured_features, &reference_features)
            .expect("expected alignment from a 17 s capture with pre-roll");
        assert!((hit.speed - 1.0).abs() < 0.002, "speed was {}", hit.speed);
        assert!(
            (hit.shift_sec + 1.76).abs() < 0.15,
            "shift was {}",
            hit.shift_sec
        );
        assert!(hit.confidence >= 0.65, "confidence was {}", hit.confidence);
        assert!(hit.windows_matched >= 2);
    }

    #[test]
    fn aligns_capture_past_old_positive_shift_limit() {
        let reference = synth_signal(160.0, 7);
        let reference_features = extract_band_features(&reference, TARGET_SAMPLE_RATE);
        let captured = make_capture(&reference, 1.0, 132.5, 24.0);
        let captured_features = extract_band_features(&captured, TARGET_SAMPLE_RATE);
        let hit = align_audio_features(&captured_features, &reference_features)
            .expect("expected alignment past the old 120 s shift limit");
        assert!((hit.speed - 1.0).abs() < 0.001, "speed was {}", hit.speed);
        assert!(
            (hit.shift_sec - 132.5).abs() < 0.12,
            "shift was {}",
            hit.shift_sec
        );
    }

    #[test]
    fn rejects_unrelated_audio() {
        let reference = reference_audio();
        let reference_features = extract_band_features(&reference, TARGET_SAMPLE_RATE);
        let unrelated = synth_signal(24.0, 911);
        let captured_features = extract_band_features(&unrelated, TARGET_SAMPLE_RATE);
        assert!(align_audio_features(&captured_features, &reference_features).is_none());
    }

    #[test]
    fn rejects_short_audio() {
        let reference = reference_audio();
        let reference_features = extract_band_features(&reference, TARGET_SAMPLE_RATE);
        let captured = make_capture(&reference, 1.0, 4.0, 4.0);
        let captured_features = extract_band_features(&captured, TARGET_SAMPLE_RATE);
        assert!(align_audio_features(&captured_features, &reference_features).is_none());
    }
}
