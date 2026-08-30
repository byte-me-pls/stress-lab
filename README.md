# Stress Lab

A multi-process load test for [FishNet](https://github.com/FirstGearGames/FishNet) games.

The Editor hosts. Every bot is a **separate headless development build** with its own transport,
serializer, player loop and GC heap. What comes back is what a second machine would actually have
measured, including packing, sockets and per-connection fan-out, rather than what a bot swarm
sharing your Play Mode session can show you.

```
Tools ▸ Stress Lab
```

## Why separate processes

Spawning twenty fake players in one Play Mode session measures your simulation. It does not measure
serialization, transport queues, per-connection fan-out, or the second GC heap a real client pays
for, because there is no second process to pay for them.

This matters most for bugs that only exist on the machine that is *watching*. Here is the finding
that made this tool exist:

| | Largest bone jump a spectator saw |
| --- | --- |
| Snapshot replay at 20 Hz | **0.26 m** |
| Observer-side simulation at 5 Hz | **16.45 m** |

Same scene, same players, one changed networking setting. The regression only existed on machines
watching *someone else* fall, so it survived every session of solo playtesting. Three separate
client processes reported it within centimetres of each other on the first run that measured it.

## Install

**Package Manager**, via `Add package from git URL`:

```
https://github.com/byte-me-pls/stress-lab.git
```

**Or** drop the folder into `Assets/StressLab/`.

Requires FishNet and a `NetworkManager` in your scene. The probe installs itself onto it; there is
nothing to add by hand. Editor and development builds only. The runtime component disables itself in
a release player.

## Quick start

Register once, from a `RuntimeInitializeOnLoadMethod`, so the Editor host and every headless client
pick it up with no scene setup:

```csharp
using StressLab;
using UnityEngine;

public static class MyGameStressLab
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Register()
    {
        StressLabSetup.BotFactory = () => new MyStressBot();
        StressLabSetup.SceneName  = "Gameplay";
    }
}
```

Then:

1. **Build client** once, in edit mode.
2. Enter play mode yourself.
3. **Start test.**

The lab hosts locally, launches the client processes, waits until they have all connected, and starts
everyone counting on one shared edge. Results land in `Logs/StressLab/<timestamp>/`.

## The bot

The one piece the library cannot write for you, because only your game knows what playing it looks
like.

```csharp
public sealed class MyStressBot : IStressBot
{
    public float ElapsedSeconds { get; private set; }

    // Return false until your player has spawned; the lab retries every frame.
    public bool TryAttach(int agentIndex, in StressProfile profile) { ... }

    // Every process reaches this on the same edge, right after counters are cleared.
    public void BeginMeasurement() { ... }

    // Hand input back.
    public void Detach() { ... }
}
```

Drive your **real input path**, not the character controller directly. The whole point of a separate
process is that everything upstream of the network is included too. `agentIndex` is there so you can
stagger behaviour and avoid every bot doing the same thing on the same frame.

## Setup surface

Everything a game can plug in, on `StressLabSetup`:

| Member | Default | What it is for |
| --- | --- | --- |
| `BotFactory` | **required** | Builds the thing that plays your game |
| `Session` | `FishNetStressSession` | Override when a lobby service, Steam or a custom transport picker owns your connection setup |
| `LoadFactory` | none | A networked physics prefab the host spawns and keeps moving, for extra traffic |
| `SceneName` | empty | Scene the host loads for a run; leave empty to stay put |
| `ExtraClientArguments` | empty | Extra command line flags for every client process |

`IStressSession` is two methods, `StartHost(sceneName)` and `JoinClient(address)`, plus `InSession`
and `IsHost`. The default drives FishNet directly; implement your own if something else owns
connecting.

## Metrics

Frame p95, GC per frame, RTT and jitter, tick interval and bursts, and bandwidth are measured for
you. Anything specific to your game gets a named channel:

```csharp
// Sampled every frame a spectator renders a ragdoll.
// If this ever goes quiet the probe is broken and the run cannot be trusted.
StressMetrics.Track("ragdoll.visible-step", maximum: 0.35f);

// Only fires when the server rejects a move. Never firing is the good outcome.
StressMetrics.Track("motor.server-correction", maximum: 0.5f, expectSamples: false);

// Recorded, not gated.
StressMetrics.Track("physics.contact-count");

// From the code that knows the number, once per event:
StressMetrics.Report("ragdoll.visible-step", step);
```

`maximum` turns a channel into a pass/fail gate. `expectSamples` defaults to `true`, so the safe
behaviour is what you get by leaving it out. Turn it off for anything that measures an exceptional
event, or every healthy run will fail for lack of a problem to report.

Reporting from a hot path? Keep the handle and skip the lookup:

```csharp
static readonly StressMetricHandle Step = StressMetrics.Track("ragdoll.visible-step", 0.35f);
...
Step.Report(value);
```

## Verdicts

```
INCOMPLETE           clients did not all connect and run the full window
MEASUREMENT_INVALID  a continuous metric produced no samples
FAIL                 a gated metric went past its limit
PERFORMANCE_LIMIT    behaviour held, frame or GC budget did not
PASS                 everything measured, everything inside its limit
```

`MEASUREMENT_INVALID` is the one worth explaining. An earlier version of this tool reported a clean
pass while the metric behind it had stopped reporting entirely. A dead probe and a healthy system
both send zero. A run can no longer be green on a measurement nobody made.

That is also why `expectSamples` exists: the rule is only honest if the tool can tell the difference
between a probe that died and an event that correctly never happened.

## Reading the numbers

- **Clients run `-batchmode -nographics`.** Their frame times are your network and physics cost with
  the renderer removed. Useful, but not an answer to "will it hold 60 fps".
- **Host figures include the Editor.** GC especially. Judge from the client reports; the host row is
  context, not evidence.
- **Latency is applied in every process**, the host included, so measured round trip lands nearer
  four times the slider than two. Read the number, not the label.
- **A per-frame metric is frame-rate dependent.** A slow frame means more motion between two
  rendered poses, which can look like a replication error and is not one. Gate such metrics on the
  headless clients, where the frame rate is high and even.

Each run directory holds one JSON and one log per client plus `session-report.json` for the run. The
**Reports** tab reads them back without leaving the Editor.

## Profiles

Three presets, all editable in the window:

| | Players | Duration | Props | Latency | Loss |
| --- | --- | --- | --- | --- | --- |
| Realistic | 4 | 90 s | 32 | 80 ms | 1% |
| Saturation | 8 | 120 s | 72 | 140 ms | 3% |
| Breaking point | 12 | 180 s | 140 | 220 ms | 8% |

Frame and GC budgets are part of the profile, not baked into the tool.

## Troubleshooting

**Clients connect but nothing happens.** No bot is registered. The window warns about this above the
profile buttons.

**A warning is flooding client logs and you cannot see where from.** Stack traces are suppressed in
client processes so routine chatter does not show up as GC in the report. Add `-stresslab-trace` to
`ExtraClientArguments` to put them back for one run.

**Over-capacity profiles refuse connections.** The transport's development connection ceiling is
raised before hosting, but a transport that snapshots the limit elsewhere may need its own setting.

## Limits

It reaches into FishNet's latency simulator, bandwidth display, Multipass and connection ceiling.
Those are the parts most likely to move under a version bump.

It has been used in anger on one project. The approach is proven: it found a real 60x regression and
a false pass. The packaged form here is young. Issues and PRs welcome.

## License

MIT.
