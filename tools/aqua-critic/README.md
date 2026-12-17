# aqua-critic

Quantitative offline audio evaluation harness for AquaSynth patches and rendered WAV cues.

Combines four independent signal and perceptual views without editing `.aqua` patches or duplicating Faust DSP compilation or `aqua-ear` signal detectors:

1. **Deterministic JTFS** (`scrapl` `TimeFrequencyScatteringTorch`): RMS-normalized 16 kHz (`N = 32768`) spectrotemporal scattering distance (`jtfs_l1`, `jtfs_l2`, `jtfs_cosine`) plus a **ref-Nyquist bandmatched view** (`jtfs_bandmatched_*`, low-passed at `0.45 * min(cand_sr, ref_sr, 16000)`) so low-sample-rate MWO references (`6.85–22.9 kHz`) are compared fairly against 48 kHz Faust renders.
2. **LAION-CLAP** (`transformers.ClapModel` `laion/larger_clap_general`): blind target vs adversarial failure-mode softmax classification (`clap_target_prob`, `clap_margin`, `clap_top_label`) and L2-normalized audio embedding cosine against the reference (`clap_ref_audio_cosine`).
3. **Meta Audiobox Aesthetics** (`audiobox_aesthetics.infer.AesPredictor`): `PQ` (Production Quality), `PC` (Production Complexity), `CE` (Content Enjoyment), and `CU` (Content Usefulness) for candidate, reference, and `cand - ref` deltas. Decoded via `soundfile` into `(channels, samples)` tensor dicts.
4. **Signal-fact detectors** (`../aqua-ear/aqua_ear.py` `analyze()`): `double_hit`, `click_step_dc`, `clipping_true_peak`, `overlapping_tails`, `abrupt_end`, onset counts, and LUFS.

## Yggdrasil Setup

All Python ML inference, Faust native rendering, and `.NET` builds/tests run on `yggdrasil` (Debian 13 x86_64, CPU-only, Python 3.13.5, dotnet 10.0.403):

```bash
# 1. Native Faust + symlink for AquaSynthFaustToolchain
sudo apt-get update && sudo apt-get install -y faust
sudo ln -sf /usr/lib/x86_64-linux-gnu/libfaust.so.2 /usr/lib/libfaust.so

# 2. Pinned CultLib worktree + AquaSynth build
git -C ~/nibu-ci/CultLib worktree add ~/aquasynth-cultlib-pin abd1a92eb24e1af3fc7cdd1bf98a88dbdebc2938
export CULTLIB_ROOT=~/aquasynth-cultlib-pin
dotnet build AquaSynth.sln -c Release -p:UseSharedCompilation=false -nodeReuse=false --disable-build-servers
dotnet build tools/FaustNativeRender/FaustNativeRender.csproj -c Release -p:UseSharedCompilation=false -nodeReuse=false --disable-build-servers

# 3. CPU Python 3.13 venv (/opt/venvs/aquasynth-critic)
sudo mkdir -p /opt/venvs/aquasynth-critic
sudo chown -R gamecultadmin:gamecultadmin /opt/venvs/aquasynth-critic
python3 -m venv /opt/venvs/aquasynth-critic
/opt/venvs/aquasynth-critic/bin/pip install --index-url https://download.pytorch.org/whl/cpu torch==2.9.1+cpu torchaudio==2.9.1+cpu
/opt/venvs/aquasynth-critic/bin/pip install scrapl-loss transformers audiobox-aesthetics soundfile scipy numpy librosa pyyaml matplotlib

# 4. Haven reference WAVs (synced outside git)
export AQUASYNTH_HAVEN_REFS=~/aquasynth-haven-refs
```

## CLI

```bash
# Single pair evaluation
/opt/venvs/aquasynth-critic/bin/python tools/aqua-critic/critic.py evaluate \
  --cand tools/aqua-critic/out/renders/SC1.wav \
  --ref ~/aquasynth-haven-refs/SC1.wav \
  --family shell_casing \
  --out tools/aqua-critic/out/sc1.json

# Manifest batch render + evaluate
/opt/venvs/aquasynth-critic/bin/python tools/aqua-critic/critic.py batch \
  --manifest patches/haven/haven_reloads_actuators_ui.yaml \
  --patch-filter shell_casing \
  --ref-root ~/aquasynth-haven-refs

# Full baseline calibration (Haven SC1..SC9 refs, rendered SC1..SC9, spot patches, synthetic foils)
/opt/venvs/aquasynth-critic/bin/python tools/aqua-critic/critic.py calibrate \
  --ref-root ~/aquasynth-haven-refs

# Unit tests
/opt/venvs/aquasynth-critic/bin/python -m unittest -v test_critic
```

## Metric Limits

- **CLAP prompt bias & short bursts:** CLAP operates at 48 kHz on short ~0.7–2.1 s SFX; blind foil margins depend on prompt phrasing and can still rank noisy metallic transients near gunshots or lasers unless contrasted with domain foils.
- **JTFS sample-rate asymmetry:** Many Haven MWO reference WAVs are stored at `6.85–22.9 kHz`. Full-band 16 kHz JTFS penalizes 48 kHz synthesis energy above the reference Nyquist; check `jtfs_bandmatched_cosine` / `jtfs_bandmatched_l1` alongside `jtfs_cosine`.
- **Audiobox Aesthetics domain:** Trained primarily on general audio/speech/music; treat `PQ/PC/CE/CU` as relative production-polish signals (`cand - ref` delta) rather than absolute sound-design verdicts.
- **Onset detectors:** `double_hit` and `overlapping_tails` in `aqua_ear` are signal facts (expected on multi-bounce shell casings), not hard gate failures.
- **Polish gate (`evaluate_gate`):** Fails closed on empty/`<16`-sample/non-finite/near-silent (`peak < 1e-4`) audio, hard `aqua_ear` defects (`clipping_true_peak`, `click_step_dc`, `abrupt_end`), blind CLAP foil wins or non-positive margin, `jtfs_bandmatched_cosine < 0.70`, and `clap_ref_audio_cosine < 0.70`. `resolve_prompt_family` requires an explicit `--family` or mapped `--patch` stem.

## Baseline Calibration (`59aa45d`)

Measured on `yggdrasil` via `critic.py calibrate --ref-root ~/aquasynth-haven-refs` (using `FaustNativeRender` on Linux `libfaust.so.2`, `CPU PyTorch 2.9.1+cpu`, `laion/larger_clap_general`, `facebook/audiobox-aesthetics`, and `scrapl` `TimeFrequencyScatteringTorch`):

### Haven `SC1..SC9` References (self-reference: 9/9 PASS)

| Cue | Gate | `band_hz` | `band_cos` | `clap_p` | `clap_margin` | `ref_cos` | `clap_top_label` | `PQ` | `aqua_ear` fired |
|---|---|---:|---:|---:|---:|---:|---|---:|---|
| `SC1.wav` | PASS | 3083.8 | 1.000 | 0.986 | +0.979 | 1.000 | low pitched dull metallic impact and hollow brass canister drop | 6.69 | `double_hit`, `overlapping_tails` |
| `SC2.wav` | PASS | 4528.8 | 1.000 | 0.986 | +0.979 | 1.000 | short heavy metallic thump and bounce | 6.84 | `double_hit` |
| `SC3.wav` | PASS | 5395.5 | 1.000 | 0.978 | +0.960 | 1.000 | short heavy metallic thump and bounce | 6.74 | `double_hit`, `overlapping_tails` |
| `SC4.wav` | PASS | 5973.8 | 1.000 | 0.877 | +0.792 | 1.000 | short heavy metallic thump and bounce | 7.32 | `double_hit` |
| `SC5.wav` | PASS | 7200.0 | 1.000 | 0.839 | +0.693 | 1.000 | short heavy metallic thump and bounce | 7.34 | `double_hit`, `overlapping_tails` |
| `SC6.wav` | PASS | 7129.4 | 1.000 | 0.997 | +0.994 | 1.000 | short heavy metallic thump and bounce | 7.28 | `double_hit`, `overlapping_tails` |
| `SC7.wav` | PASS | 7200.0 | 1.000 | 0.923 | +0.851 | 1.000 | short heavy metallic thump and bounce | 7.33 | `double_hit`, `overlapping_tails` |
| `SC8.wav` | PASS | 5973.8 | 1.000 | 0.989 | +0.979 | 1.000 | short heavy metallic thump and bounce | 6.60 | `double_hit` |
| `SC9.wav` | PASS | 7200.0 | 1.000 | 0.912 | +0.839 | 1.000 | short heavy metallic thump and bounce | 7.35 | `double_hit`, `overlapping_tails` |

### Haven `SC2..SC9` vs `SC1.wav` (cross-cue: 8/8 PASS)

| Cue | Gate | `band_cos` | `ref_cos` | `clap_p` | `clap_margin` | `PQ` (`dPQ`) | `clap_top_label` |
|---|---|---:|---:|---:|---:|---:|---|
| `SC2.wav` | PASS | 0.982 | 0.913 | 0.986 | +0.979 | 6.84 (+0.16) | short heavy metallic thump and bounce |
| `SC3.wav` | PASS | 0.964 | 0.884 | 0.978 | +0.960 | 6.74 (+0.06) | short heavy metallic thump and bounce |
| `SC4.wav` | PASS | 0.962 | 0.875 | 0.877 | +0.792 | 7.32 (+0.63) | short heavy metallic thump and bounce |
| `SC5.wav` | PASS | 0.944 | 0.872 | 0.839 | +0.693 | 7.34 (+0.65) | short heavy metallic thump and bounce |
| `SC6.wav` | PASS | 0.907 | 0.863 | 0.997 | +0.994 | 7.28 (+0.59) | short heavy metallic thump and bounce |
| `SC7.wav` | PASS | 0.910 | 0.883 | 0.923 | +0.851 | 7.33 (+0.64) | short heavy metallic thump and bounce |
| `SC8.wav` | PASS | 0.944 | 0.850 | 0.989 | +0.979 | 6.60 (-0.08) | short heavy metallic thump and bounce |
| `SC9.wav` | PASS | 0.910 | 0.870 | 0.912 | +0.839 | 7.35 (+0.67) | short heavy metallic thump and bounce |

### Rendered `59aa45d` `shell_casing.aqua` `SC1..SC9` vs Haven Refs (9/9 FAIL)

| Cue | Gate | `jtfs_l1` | `jtfs_cos` | `band_cos` | `clap_p` | `clap_margin` | `ref_cos` | `PQ` (`dPQ`) | `clap_top_label` |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| `SC1.wav` | FAIL | 2.183 | 0.208 | 0.204 | 0.015 | -0.750 | 0.355 | 8.21 (+1.52) | wooden xylophone or marimba mallet melody |
| `SC2.wav` | FAIL | 2.258 | 0.196 | 0.193 | 0.001 | -0.950 | 0.234 | 8.41 (+1.57) | wooden xylophone or marimba mallet melody |
| `SC3.wav` | FAIL | 2.086 | 0.201 | 0.194 | 0.002 | -0.963 | 0.370 | 8.27 (+1.53) | wooden xylophone or marimba mallet melody |
| `SC4.wav` | FAIL | 1.810 | 0.232 | 0.237 | 0.128 | -0.639 | 0.445 | 8.15 (+0.83) | wooden xylophone or marimba mallet melody |
| `SC5.wav` | FAIL | 1.790 | 0.199 | 0.198 | 0.415 | -0.004 | 0.275 | 8.12 (+0.78) | wooden xylophone or marimba mallet melody |
| `SC6.wav` | FAIL | 2.182 | 0.205 | 0.205 | 0.717 | +0.448 | 0.392 | 8.22 (+0.95) | heavy metal or brass shell casing ... |
| `SC7.wav` | FAIL | 1.942 | 0.173 | 0.174 | 0.770 | +0.599 | 0.316 | 8.19 (+0.86) | spent brass cartridge casing ... |
| `SC8.wav` | FAIL | 2.151 | 0.207 | 0.205 | 0.014 | -0.950 | 0.412 | 8.27 (+1.67) | wooden xylophone or marimba mallet melody |
| `SC9.wav` | FAIL | 1.929 | 0.170 | 0.170 | 0.987 | +0.977 | 0.308 | 8.19 (+0.84) | heavy metal or brass shell casing ... |

### Spot Haven Patches (3/3 FAIL) & Synthetic Adversarial Foils (4/4 FAIL)

| Cue | Gate | `jtfs_l1` | `jtfs_cos` | `band_cos` | `clap_p` | `clap_margin` | `ref_cos` | `PQ` (`dPQ`) | Notes |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| `SPOT:erml_laser` | FAIL | 1.137 | 0.510 | 0.510 | 0.801 | +0.603 | 0.578 | 5.84 (-0.97) | `clan micro.wav` (`band_cos`, `ref_cos < 0.70`) |
| `SPOT:heavy_gauss` | FAIL | 0.583 | 0.784 | 0.784 | 0.956 | +0.934 | 0.665 | 6.56 (-0.83) | `ref_cos < 0.70`; `aqua_ear` `click_step_dc`, `clipping_true_peak` |
| `SPOT:heavy_reload` | FAIL | 0.754 | 0.507 | 0.507 | 0.969 | +0.940 | 0.586 | 7.11 (-0.15) | `CannonReload2.wav` (`band_cos`, `ref_cos < 0.70`) |
| `foil_xylophone` | FAIL | 1.939 | 0.294 | 0.297 | 0.001 | -0.996 | 0.273 | 7.82 (+1.13) | top: wooden xylophone or marimba mallet melody |
| `foil_bongo` | FAIL | 1.672 | 0.501 | 0.501 | 0.001 | -0.990 | 0.392 | 7.70 (+1.01) | top: wooden xylophone or marimba mallet melody |
| `foil_8bit` | FAIL | 1.932 | 0.294 | 0.309 | 0.000 | -1.000 | 0.157 | 7.90 (+1.21) | top: 8-bit chiptune; `aqua_ear` `click_step_dc` |
| `foil_footsteps` | FAIL | 2.301 | 0.358 | 0.363 | 0.161 | -0.648 | 0.628 | 6.23 (-0.46) | top: bongo or hand drum percussion solo |
