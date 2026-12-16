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
- **Onset detectors:** `double_hit` and `overlapping_tails` in `aqua_ear` are signal facts (expected on multi-bounce shell casings), not hard gate failures; the critic gate rejects hard defects (`clipping_true_peak`, `click_step_dc`, `abrupt_end`) and CLAP foil wins.

## Baseline Calibration (`59aa45d`)

*Pending baseline calibration run on `yggdrasil`.*
