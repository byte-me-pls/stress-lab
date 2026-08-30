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

Requires FishNet and a `NetworkManager` in your scene. The measurement probe installs itself onto
that NetworkManager the first time a run starts, so there is no component to add by hand. Editor and
development builds only; the runtime component disables itself in a release player.

## How a run works

Worth reading once, because most setup problems are easier to spot if you know the order things
happen in.

1. **You build the client.** One headless development build of your game, written to
   `Builds/StressLab/`. Do this once in edit mode, and again whenever you change code the bots run.
2. **You enter play mode.** The lab does not do this for you, so you keep control of how your game
   boots.
3. **You press Start test.** The lab starts a local host through `IStressSession`, loads the scene
   you named, installs your bot on the Editor's own player, and starts the physics load generator if
   you registered one.
4. **Client processes launch.** One per configured client, each with `-batchmode -nographics` and a
   set of `-stresslab-*` arguments carrying the profile. Each one connects back to the host over
   localhost.
5. **The lab waits for everyone.** Nothing is measured until every client has connected. If they do
   not all arrive within 45 seconds the run stops and says how many did.
6. **One shared start.** The host writes a `measurement.start` file, every process arms, and one
   frame later the counters are cleared and measurement begins. That extra frame exists so the
   allocations your bot makes while finding its components are not billed to your game.
7. **The window runs.** Each process accumulates its own peaks locally. Nothing is written to disk
   during measurement, because writing JSON mid-run used to be the largest GC spike in the report.
8. **Reports.** Each client writes its JSON once and exits. The host collects them, computes a
   verdict, and writes `session-report.json`.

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

`BeforeSceneLoad` matters: the same code path runs in the Editor and inside every headless client, and
a client needs this registered before it tries to connect.

## Connecting your game

The default session driver bypasses your menus entirely and drives FishNet directly:

```csharp
ServerManager.StartConnection();                              // host
ClientManager.StartConnection();                              // the host's own client
SceneManager.LoadGlobalScenes(new SceneLoadData(sceneName));  // straight to gameplay
ClientManager.StartConnection("127.0.0.1");                   // in each client process
```

If your game boots into gameplay with FishNet's own `PlayerSpawner`, that is all you need. Three
situations need a few lines from you instead:

**Your transport cannot dial localhost.** A Steam-only setup has no `127.0.0.1` to connect to. If
Multipass carries a Tugboat alongside Steam you are fine; otherwise point the lab at whatever your
game calls a local session.

**Your player spawns after a lobby handshake.** Character select, team assignment, a ready button:
the bot looks for a player it owns, does not find one, and retries every frame until it times out.
This is the most common reason a run sits there doing nothing.

**You use a custom authenticator.** The bot clients have to pass it like anyone else.

All three are the same fix. `IStressSession` is two methods:

```csharp
public sealed class MyStressSession : IStressSession
{
    public bool InSession => MyLobby.Current != null && MyLobby.Current.Connected;
    public bool IsHost    => MyLobby.Current != null && MyLobby.Current.IsHost;

    // Skip the menus and open whatever your game calls a local session.
    public bool StartHost(string sceneName) => MyLobby.HostLocal(sceneName);

    // Join the host this process was pointed at.
    public bool JoinClient(string address) => MyLobby.JoinLocal(address);
}

StressLabSetup.Session = new MyStressSession();
```

Four lines of body, in practice. The point is that the lab never has to understand your lobby, only
ask it for a session.

## The bot

The one piece the library cannot write for you, because only your game knows what playing it looks
like.

```csharp
public sealed class MyStressBot : IStressBot
{
    public float ElapsedSeconds { get; private set; }

    // Called every frame until it returns true. Find the player this process owns, and take
    // over its input. Returning false is normal for the first few seconds.
    public bool TryAttach(int agentIndex, in StressProfile profile) { ... }

    // Every process reaches this on the same edge, right after counters are cleared.
    // Start your clock here, not in TryAttach.
    public void BeginMeasurement() { ... }

    // Give input back to the player.
    public void Detach() { ... }
}
```

Three things worth getting right:

**Drive your real input path.** Feed the same struct your input system feeds, do not call the
character controller directly. The whole point of a separate process is that everything upstream of
the network is included in the measurement too.

**Use `agentIndex` to stagger.** It is the client number, starting at 1. Offset your timers by it,
otherwise every bot jumps on the same frame and you measure a synchronised spike rather than
realistic traffic.

**Report `ElapsedSeconds` honestly.** The host uses it to decide whether a client actually ran the
full window. A client that connected but sat idle should not count as a completed run.

## Setup surface

Everything a game can plug in, on `StressLabSetup`:

| Member | Default | What it is for |
| --- | --- | --- |
| `BotFactory` | **required** | Builds the thing that plays your game |
| `Session` | `FishNetStressSession` | Override when a lobby service, Steam or a custom transport picker owns your connection setup |
| `LoadFactory` | none | A networked physics prefab the host spawns and keeps moving, for extra traffic |
| `SceneName` | empty | Scene the host loads for a run; leave empty to stay put |
| `ExtraClientArguments` | empty | Extra command line flags for every client process |

`ExtraClientArguments` is how you tell a client process it is not a real player. Passing your own
`-no-steam` style flag is the usual reason to reach for it.

## Metrics

Measured for you in every process, with no setup:

| | What it tells you |
| --- | --- |
| Frame p95 | The slow tail, not the average. One frame in twenty is at least this bad |
| GC per frame | Allocation in the worst frame of the run. The number that turns into hitches |
| RTT, jitter, p95 | Round trip as FishNet sees it, plus how stable it is |
| Tick interval, jitter, bursts | Whether the simulation clock is actually keeping time |
| Bandwidth in and out | Per second, client and server side separately |
| Physics time | `Physics.Simulate` cost |

Anything specific to your game gets a named channel:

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

Each channel keeps a peak value and a peak rate per run. Reporting from a hot path? Keep the handle
and skip the dictionary lookup:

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

They are checked in that order, and the first one that applies wins. Completeness comes first
because nothing else means anything if half the clients never arrived. Measurement validity comes
next, before any pass or fail, for the reason below. Behaviour is judged before performance, because
a game that is wrong quickly is still wrong.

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
- **Peaks, not averages.** Every figure in a report is the worst value seen in the run. An average
  would hide exactly the spike you are looking for.

## What a run leaves behind

```
Logs/StressLab/20260830-015050/
  measurement.start      the shared start signal
  client-01.json         one report per client process
  client-01.log          full Unity log for that process
  ...
  session-report.json    the run: profile, verdict, host peaks, every client
```

The **Reports** tab reads these back inside the Editor, newest first, with a per client breakdown
and each metric marked against its limit. The raw JSON is there for CI or diffing two runs.

## Profiles

Three presets, all editable in the window:

| | Players | Duration | Props | Latency | Loss |
| --- | --- | --- | --- | --- | --- |
| Realistic | 4 | 90 s | 32 | 80 ms | 1% |
| Saturation | 8 | 120 s | 72 | 140 ms | 3% |
| Breaking point | 12 | 180 s | 140 | 220 ms | 8% |

Frame and GC budgets are part of the profile, not baked into the tool. Breaking point is meant to
fail; the useful part is where and how.

## Troubleshooting

**Clients connect but nothing happens.** No bot is registered, or your player has not spawned for
the bot to take over. The window warns about the first case above the profile buttons.

**Only some clients connect.** Check the transport connection ceiling. The lab raises it before
hosting, but a transport that reads the limit while opening its listener may need its own setting.

**A warning is flooding client logs and you cannot see where from.** Stack traces are suppressed in
client processes so routine chatter does not show up as GC in the report. Add `-stresslab-trace` to
`ExtraClientArguments` to put them back for one run.

**Every run says MEASUREMENT_INVALID.** A gated metric is not firing. Either the probe is genuinely
broken, which is the point, or it only fires on an exceptional event and should be registered with
`expectSamples: false`.

**The build button is disabled.** It only works in edit mode. Start test only works in play mode.

## Limits

It reaches into FishNet's latency simulator, bandwidth display, Multipass and connection ceiling.
Those are the parts most likely to move under a version bump.

It has been used in anger on one project. The approach is proven: it found a real 60x regression and
a false pass. The packaged form here is young. Issues and PRs welcome.

## License

MIT.
