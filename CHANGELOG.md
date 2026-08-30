# Changelog

## 0.1.0

First public release. Extracted from in-house tooling after it found a 60x ragdoll replication
regression that solo playtesting could not surface.

- Editor host plus N headless client processes, launched and collected by one window.
- Built-in metrics: frame p95, GC per frame, RTT and jitter, tick interval and bursts, bandwidth.
- Named metric channels with optional pass/fail gates for anything game specific.
- `MEASUREMENT_INVALID` verdict: a continuous metric that reported nothing cannot be a pass.
- Latency, packet loss and out-of-order simulation per run.
- Reports tab reads past runs back inside the Editor.
