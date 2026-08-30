using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using FishNet;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace StressLab.Editor
{
    /// <summary>
    /// Builds and launches real client processes around an Editor host, then collects what they saw.
    /// Unlike an in-scene bot swarm every client here has its own transport, serializer, player loop
    /// and GC heap, so the numbers include everything a second machine would pay for.
    /// </summary>
    public sealed class StressLabWindow : UnityEditor.EditorWindow
    {
        private const double ConnectionTimeout = 45d;

        private static readonly string BuildDirectory =
            Path.GetFullPath(Path.Combine("Builds", "StressLab"));
        private static readonly string ClientExecutable =
            Path.Combine(BuildDirectory, "StressLabClient.exe");
        private static readonly string ReportRoot =
            Path.GetFullPath(Path.Combine("Logs", "StressLab"));

        private readonly List<Process> _clients = new List<Process>(16);
        private readonly List<StressMetricResult> _hostMetrics = new List<StressMetricResult>(8);

        [SerializeField] private StressProfile _profile = StressProfile.Realistic;
        [SerializeField] private int _tab;

        private Vector2 _scroll;
        private Vector2 _reportScroll;
        private bool _pendingLaunch;
        private bool _running;
        private bool _arming;
        private bool _measuring;
        private bool _waitingForReports;
        private double _launchDeadline;
        private double _reportDeadline;
        private double _measurementEndsAt;
        private double _nextRepaint;
        private string _status = "Idle";
        private string _runDirectory;
        private string _startSignalPath;
        private string _lastReportPath;
        private int _peakRemoteClients;

        private string[] _runFolders = Array.Empty<string>();
        private int _selectedRun = -1;
        private StressSessionReport _openReport;

        [MenuItem("Tools/Stress Lab", priority = 200)]
        public static void Open() => GetWindow<StressLabWindow>("Stress Lab");

        private void OnEnable()
        {
            minSize = new Vector2(720f, 560f);
            if (_profile.DurationSeconds <= 0f)
                _profile = StressProfile.Realistic;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            RefreshRunList();
        }

        private void OnDisable()
        {
            EditorApplication.update -= Tick;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            if (_running || _pendingLaunch || _clients.Count > 0)
                Stop("Window closed, so the test was cut short.");
        }

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode &&
                (_running || _pendingLaunch || _clients.Count > 0))
                Stop("Play mode ended, so the test was cut short.");
        }

        private void OnGUI()
        {
            _tab = GUILayout.Toolbar(_tab, new[] { "Run", "Reports" }, GUILayout.Height(24f));
            EditorGUILayout.Space(4f);
            if (_tab == 0)
                DrawRunTab();
            else
                DrawReportsTab();
        }

        // ---------------------------------------------------------------- run tab

        private void DrawRunTab()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.HelpBox(
                "The Editor is the host. Each bot is a separate headless development build, so what you " +
                "measure includes real packing, sockets, per-connection fan-out and separate GC heaps.",
                MessageType.Info);

            if (!StressLabSetup.IsConfigured)
                EditorGUILayout.HelpBox(
                    "No bot is registered. Set StressLabSetup.BotFactory from a " +
                    "RuntimeInitializeOnLoadMethod, or the clients will connect and stand still.",
                    MessageType.Warning);

            GUILayout.Label("Profile", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button($"Realistic ({StressProfile.Realistic.TotalPlayers} players)"))
                    _profile = StressProfile.Realistic;
                if (GUILayout.Button($"Saturation ({StressProfile.Saturation.TotalPlayers} players)"))
                    _profile = StressProfile.Saturation;
                if (GUILayout.Button($"Breaking point ({StressProfile.BreakingPoint.TotalPlayers} players)"))
                    _profile = StressProfile.BreakingPoint;
            }

            EditorGUILayout.Space(6f);
            GUILayout.Label("Load", EditorStyles.boldLabel);
            _profile.ClientCount = EditorGUILayout.IntSlider("Clients", _profile.ClientCount, 1, 15);
            _profile.DurationSeconds = EditorGUILayout.Slider(
                "Duration (s)", _profile.DurationSeconds, 10f, 300f);
            _profile.PhysicsProps = EditorGUILayout.IntSlider(
                "Physics props", _profile.PhysicsProps, 0, 200);
            _profile.PropImpulseInterval = EditorGUILayout.Slider(
                "Prop nudge (s)", _profile.PropImpulseInterval, 0.05f, 1f);
            _profile.BotActionInterval = EditorGUILayout.Slider(
                "Bot action (s)", _profile.BotActionInterval, 0.5f, 20f);

            EditorGUILayout.Space(6f);
            GUILayout.Label("Network conditions", EditorStyles.boldLabel);
            _profile.OneWayLatencyMs = EditorGUILayout.IntSlider(
                "Latency (ms)", _profile.OneWayLatencyMs, 0, 500);
            _profile.PacketLoss = EditorGUILayout.Slider("Packet loss", _profile.PacketLoss, 0f, 0.25f);
            _profile.OutOfOrder = EditorGUILayout.Slider("Out of order", _profile.OutOfOrder, 0f, 0.25f);
            EditorGUILayout.HelpBox(
                "Latency is applied in every process, the host included, so round trip lands near four " +
                "times this number rather than two.", MessageType.None);

            EditorGUILayout.Space(6f);
            GUILayout.Label("Budgets", EditorStyles.boldLabel);
            _profile.FrameBudgetMs = EditorGUILayout.Slider(
                "Frame p95 (ms)", _profile.FrameBudgetMs, 4f, 100f);
            _profile.GcBudgetBytes = EditorGUILayout.IntSlider(
                "GC per frame (KB)", _profile.GcBudgetBytes / 1024, 1, 1024) * 1024;
            _profile.Clamp();

            EditorGUILayout.Space(10f);
            DrawControls();
            DrawLiveStatus();
            EditorGUILayout.EndScrollView();
        }

        private void DrawControls()
        {
            bool haveBuild = File.Exists(ClientExecutable);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(Application.isPlaying || _running || _pendingLaunch))
                {
                    if (GUILayout.Button(haveBuild ? "Rebuild client" : "Build client", GUILayout.Height(30f)))
                        BuildClient();
                }

                using (new EditorGUI.DisabledScope(
                           !Application.isPlaying || !haveBuild || _running || _pendingLaunch))
                {
                    if (GUILayout.Button("Start test", GUILayout.Height(30f)))
                        Begin();
                }

                using (new EditorGUI.DisabledScope(!_running && !_pendingLaunch && _clients.Count == 0))
                {
                    if (GUILayout.Button("Stop", GUILayout.Height(30f)))
                        Stop("Stopped by hand.");
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(
                    haveBuild ? ClientExecutable : "Build the headless client first.",
                    EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Open reports", GUILayout.Width(100f)))
                {
                    Directory.CreateDirectory(ReportRoot);
                    EditorUtility.RevealInFinder(ReportRoot);
                }
            }

            if (!Application.isPlaying)
                EditorGUILayout.HelpBox(
                    "Build once in edit mode, enter play mode yourself, then start the test. The lab " +
                    "hosts locally and starts counting once every client is connected.",
                    MessageType.None);
        }

        private void DrawLiveStatus()
        {
            EditorGUILayout.Space(8f);
            GUILayout.Label("Status", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(_status, _running ? MessageType.Info : MessageType.None);

            StressSnapshot sample = StressMetrics.Latest;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label(
                    $"Clients {RemoteClientCount()}/{_profile.ClientCount}   " +
                    $"processes {AliveProcessCount()}/{_clients.Count}   " +
                    $"props {StressLoad.SpawnedCount}");
                GUILayout.Label(
                    $"Host frame p95 {sample.FrameP95Ms:0.0} ms   " +
                    $"GC {Bytes(sample.GcAllocatedBytes)}   " +
                    $"server traffic {Bytes(sample.ServerInboundBytesPerSecond + sample.ServerOutboundBytesPerSecond)}/s");

                for (int i = 0; i < StressMetrics.MetricCount; i++)
                {
                    if (StressMetrics.TryGetLive(i, out string key, out float perSecond, out float max))
                        GUILayout.Label($"{key}   max {max:0.###}   {perSecond:0.0}/s");
                }
            }

            EditorGUILayout.LabelField(
                "Host GC includes the Editor itself. Judge from the client reports.",
                EditorStyles.miniLabel);

            if (!string.IsNullOrEmpty(_lastReportPath))
                EditorGUILayout.SelectableLabel(_lastReportPath, EditorStyles.textField,
                    GUILayout.Height(EditorGUIUtility.singleLineHeight));
        }

        // ------------------------------------------------------------ reports tab

        private void DrawReportsTab()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("Past runs", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Refresh", GUILayout.Width(70f)))
                    RefreshRunList();
            }

            if (_runFolders.Length == 0)
            {
                EditorGUILayout.HelpBox("No runs recorded yet.", MessageType.None);
                return;
            }

            int picked = EditorGUILayout.Popup(
                "Run", _selectedRun, _runFolders.Select(Path.GetFileName).ToArray());
            if (picked != _selectedRun)
            {
                _selectedRun = picked;
                LoadSelectedReport();
            }

            if (_openReport == null)
            {
                EditorGUILayout.HelpBox("Pick a run to read it.", MessageType.None);
                return;
            }

            EditorGUILayout.Space(6f);
            DrawOpenReport();
        }

        private void DrawOpenReport()
        {
            StressSessionReport report = _openReport;
            MessageType tone = report.Verdict switch
            {
                "PASS" => MessageType.Info,
                "PERFORMANCE_LIMIT" => MessageType.Warning,
                _ => MessageType.Error
            };
            EditorGUILayout.HelpBox($"{report.Verdict}: {report.Summary}", tone);

            _reportScroll = EditorGUILayout.BeginScrollView(_reportScroll);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label($"Captured {report.CapturedUtc} UTC", EditorStyles.miniLabel);
                GUILayout.Label(
                    $"{report.Profile.TotalPlayers} players, {report.Profile.DurationSeconds:0}s, " +
                    $"{report.Profile.PhysicsProps} props, {report.Profile.OneWayLatencyMs}ms, " +
                    $"{report.Profile.PacketLoss * 100f:0.0}% loss");
                GUILayout.Label(
                    $"Connected {report.ConnectedClients}/{report.Profile.ClientCount}, " +
                    $"ran full window {report.CompletedClients}/{report.Profile.ClientCount}");
            }

            GUILayout.Label("Host", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                GUILayout.Label(
                    $"frame p95 {report.HostPeakFrameP95Ms:0.0} ms   " +
                    $"GC {Bytes(report.HostPeakGcBytes)}   " +
                    $"traffic {Bytes(report.HostPeakTrafficBytesPerSecond)}/s");
                DrawMetricRows(report.HostMetrics);
            }

            GUILayout.Label("Clients", EditorStyles.boldLabel);
            if (report.Clients != null)
            {
                foreach (StressAgentReport client in report.Clients)
                {
                    using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                    {
                        GUILayout.Label(
                            $"Agent {client.AgentIndex}   " +
                            $"{(client.Connected ? "connected" : "never connected")}   " +
                            $"{client.ElapsedSeconds:0}s", EditorStyles.boldLabel);
                        GUILayout.Label(
                            $"frame p95 {client.PeakFrameP95Ms:0.0} ms   " +
                            $"GC {Bytes(client.PeakGcBytes)}   " +
                            $"RTT {client.PeakRttMs:0} ms   " +
                            $"in {Bytes(client.PeakInboundBytesPerSecond)}/s   " +
                            $"out {Bytes(client.PeakOutboundBytesPerSecond)}/s");
                        DrawMetricRows(client.Metrics);
                    }
                }
            }

            EditorGUILayout.Space(6f);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Open folder"))
                    EditorUtility.RevealInFinder(_runFolders[_selectedRun]);
                if (GUILayout.Button("Copy as text"))
                    EditorGUIUtility.systemCopyBuffer =
                        File.ReadAllText(Path.Combine(_runFolders[_selectedRun], "session-report.json"));
            }

            EditorGUILayout.EndScrollView();
        }

        private static void DrawMetricRows(StressMetricResult[] metrics)
        {
            if (metrics == null || metrics.Length == 0)
                return;

            foreach (StressMetricResult metric in metrics)
            {
                string verdict = metric.IsSilent
                    ? "SILENT - probe never fired"
                    : !metric.HasSamples
                    ? "no samples (expected)"
                    : metric.ExceedsGate
                        ? $"over limit {metric.Gate:0.###}"
                        : metric.HasGate
                            ? $"within {metric.Gate:0.###}"
                            : "recorded";
                GUILayout.Label(
                    $"    {metric.Key}   max {metric.PeakValue:0.###}   " +
                    $"{metric.PeakPerSecond:0.0}/s   ({verdict})");
            }
        }

        private void RefreshRunList()
        {
            if (!Directory.Exists(ReportRoot))
            {
                _runFolders = Array.Empty<string>();
                _selectedRun = -1;
                _openReport = null;
                return;
            }

            _runFolders = Directory.GetDirectories(ReportRoot)
                .Where(folder => File.Exists(Path.Combine(folder, "session-report.json")))
                .OrderByDescending(folder => folder)
                .ToArray();
            _selectedRun = _runFolders.Length > 0 ? 0 : -1;
            LoadSelectedReport();
        }

        private void LoadSelectedReport()
        {
            _openReport = null;
            if (_selectedRun < 0 || _selectedRun >= _runFolders.Length)
                return;

            try
            {
                string path = Path.Combine(_runFolders[_selectedRun], "session-report.json");
                _openReport = JsonUtility.FromJson<StressSessionReport>(File.ReadAllText(path));
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[StressLab] Could not read that report: {exception.Message}");
            }
        }

        // ------------------------------------------------------------------ run

        private void BuildClient()
        {
            string[] scenes = EditorBuildSettings.scenes
                .Where(scene => scene.enabled)
                .Select(scene => scene.path)
                .ToArray();
            if (scenes.Length == 0)
            {
                EditorUtility.DisplayDialog("Stress Lab", "No scenes are enabled in Build Settings.", "OK");
                return;
            }

            Directory.CreateDirectory(BuildDirectory);
            _status = "Building the client...";
            Repaint();

            BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = ClientExecutable,
                target = EditorUserBuildSettings.activeBuildTarget,
                options = BuildOptions.Development
            });

            if (report.summary.result == BuildResult.Succeeded)
            {
                _status = $"Client built, {report.summary.totalSize / (1024f * 1024f):0.0} MB.";
                Debug.Log($"[StressLab] Client ready at {ClientExecutable}");
            }
            else
            {
                _status = $"Build failed: {report.summary.result}";
                Debug.LogError($"[StressLab] Client build failed: {report.summary.result}");
            }
        }

        private void Begin()
        {
            IStressSession session = StressLabSetup.Session;
            if (session == null)
            {
                _status = "No session driver. Set StressLabSetup.Session.";
                return;
            }

            if (session.InSession && !session.IsHost)
            {
                _status = "This Editor is a client right now. Leave the session first.";
                return;
            }

            _profile.Clamp();
            StressMetrics.EnsureInstalled();
            StressMetrics.BeginRun();
            _peakRemoteClients = 0;
            _lastReportPath = string.Empty;

            _runDirectory = Path.Combine(ReportRoot,
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(_runDirectory);
            _startSignalPath = Path.Combine(_runDirectory, "measurement.start");

            StressAgent.StartHostAgent(_profile);
            StressLoad.Start(_profile);
            // The transport reads its ceiling while opening the listener, so raise it before hosting.
            StressAgent.AllowRemoteClients(_profile.ClientCount + 1);

            if (!session.IsHost && !session.StartHost(StressLabSetup.SceneName))
            {
                _status = "Could not start the local host.";
                StressAgent.StopLocal();
                StressLoad.Stop();
                return;
            }

            _pendingLaunch = true;
            _launchDeadline = EditorApplication.timeSinceStartup + ConnectionTimeout;
            _status = "Waiting for the local server to listen...";
        }

        private void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now >= _nextRepaint)
            {
                _nextRepaint = now + 0.2d;
                Repaint();
            }

            if (_pendingLaunch)
            {
                if (InstanceFinder.IsServerStarted)
                    LaunchClients();
                else if (now >= _launchDeadline)
                    Stop("The local server never started listening.");
            }

            if (!_running)
                return;

            if (_waitingForReports)
            {
                int arrived = ReadClientReports().Count;
                _status = $"Measurement over, collecting reports {arrived}/{_profile.ClientCount}";
                if (arrived >= _profile.ClientCount || now >= _reportDeadline)
                    Stop("Ran the full window.");
                return;
            }

            if (_arming)
            {
                if (!StressAgent.MeasurementStarted)
                {
                    if (now >= _launchDeadline)
                        Stop("The host agent never started measuring.");
                    else
                        _status = "Clients are in. Clearing counters for a clean start...";
                    return;
                }

                StressMetrics.BeginRun();
                _arming = false;
                _measuring = true;
                _measurementEndsAt = now + _profile.DurationSeconds;
                _status = $"Measuring {_profile.TotalPlayers} players and {_profile.PhysicsProps} props.";
                return;
            }

            int remote = RemoteClientCount();
            _peakRemoteClients = Mathf.Max(_peakRemoteClients, remote);

            if (!_measuring)
            {
                if (remote >= _profile.ClientCount)
                {
                    StressAgent.BeginMeasurement();
                    try
                    {
                        File.WriteAllText(_startSignalPath,
                            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    }
                    catch (Exception exception)
                    {
                        Stop($"Could not write the start signal: {exception.Message}");
                        return;
                    }

                    _arming = true;
                    _launchDeadline = now + 10d;
                    _status = "Clients are in. Starting everyone on the same edge...";
                }
                else if (now >= _launchDeadline)
                {
                    Stop($"Only {remote} of {_profile.ClientCount} clients connected in time.");
                }

                return;
            }

            _status = $"Running, {Math.Max(0d, _measurementEndsAt - now):0}s left, " +
                      $"{remote}/{_profile.ClientCount} clients, " +
                      $"{AliveProcessCount()}/{_clients.Count} processes.";

            if (now < _measurementEndsAt)
                return;

            // Agents write once, after their own full window. Waiting keeps JSON serialization out of
            // the measured run, where it used to be the biggest GC spike in the report.
            _measuring = false;
            _waitingForReports = true;
            _reportDeadline = now + 5d;
        }

        private void LaunchClients()
        {
            _pendingLaunch = false;
            _running = true;
            _arming = false;
            _measuring = false;
            _waitingForReports = false;
            _launchDeadline = EditorApplication.timeSinceStartup + ConnectionTimeout;

            for (int i = 1; i <= _profile.ClientCount; i++)
            {
                string logPath = Path.Combine(_runDirectory, $"client-{i:00}.log");
                string reportPath = Path.Combine(_runDirectory, $"client-{i:00}.json");
                string arguments =
                    $"-batchmode -nographics {StressLabSetup.ExtraClientArguments} " +
                    $"{StressAgent.ClientFlag} {StressAgent.AddressFlag} 127.0.0.1 " +
                    $"{StressAgent.IndexFlag} {i} " +
                    $"{StressAgent.DurationFlag} {Number(_profile.DurationSeconds)} " +
                    $"{StressAgent.LatencyFlag} {_profile.OneWayLatencyMs} " +
                    $"{StressAgent.LossFlag} {Number(_profile.PacketLoss)} " +
                    $"{StressAgent.OutOfOrderFlag} {Number(_profile.OutOfOrder)} " +
                    $"{StressAgent.ActionFlag} {Number(_profile.BotActionInterval)} " +
                    $"{StressAgent.ReportFlag} {Quote(reportPath)} " +
                    $"{StressAgent.StartSignalFlag} {Quote(_startSignalPath)} " +
                    $"-logFile {Quote(logPath)}";

                try
                {
                    Process process = Process.Start(new ProcessStartInfo
                    {
                        FileName = ClientExecutable,
                        Arguments = arguments,
                        WorkingDirectory = BuildDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (process != null)
                        _clients.Add(process);
                }
                catch (Exception exception)
                {
                    Debug.LogError($"[StressLab] Could not start client {i}: {exception.Message}");
                }
            }

            _status = $"Launched {_clients.Count} clients, waiting for them to connect...";
        }

        private void Stop(string reason)
        {
            if (!string.IsNullOrEmpty(_runDirectory))
                WriteSessionReport(reason);

            foreach (Process process in _clients)
            {
                try
                {
                    if (process != null && !process.HasExited)
                        process.Kill();
                }
                catch (Exception)
                {
                    // This window started these processes; an already exited PID is harmless.
                }
                finally
                {
                    process?.Dispose();
                }
            }

            _clients.Clear();
            if (Application.isPlaying)
            {
                StressAgent.StopLocal();
                StressLoad.Stop();
            }

            _pendingLaunch = false;
            _running = false;
            _arming = false;
            _measuring = false;
            _waitingForReports = false;
            _status = reason;
            RefreshRunList();
        }

        private void WriteSessionReport(string reason)
        {
            Directory.CreateDirectory(_runDirectory);
            List<StressAgentReport> clients = ReadClientReports();
            StressMetrics.CopyResults(_hostMetrics);
            StressPeaks peaks = StressMetrics.Peaks;

            int connected = clients.Count(c => c.Connected);
            int completed = clients.Count(c =>
                c.Connected && c.ElapsedSeconds >= _profile.DurationSeconds * 0.98f);
            int unique = clients.Select(c => c.AgentIndex).Distinct().Count();

            bool complete = _peakRemoteClients >= _profile.ClientCount &&
                            clients.Count >= _profile.ClientCount &&
                            connected >= _profile.ClientCount &&
                            completed >= _profile.ClientCount &&
                            unique >= _profile.ClientCount;

            StressVerdict verdict = Judge(complete, clients, out string note);
            StressSessionReport report = new StressSessionReport
            {
                CapturedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Verdict = StressSessionReport.Describe(verdict),
                Summary = string.IsNullOrEmpty(note) ? reason : $"{reason} {note}",
                Profile = _profile,
                PeakRemoteClients = _peakRemoteClients,
                ConnectedClients = connected,
                CompletedClients = completed,
                HostPeakFrameP95Ms = peaks.FrameP95Ms,
                HostPeakGcBytes = peaks.GcBytes,
                HostPeakTrafficBytesPerSecond = peaks.ServerTrafficBytesPerSecond,
                HostMetrics = _hostMetrics.ToArray(),
                Clients = clients.ToArray()
            };

            _lastReportPath = Path.Combine(_runDirectory, "session-report.json");
            File.WriteAllText(_lastReportPath, JsonUtility.ToJson(report, true));
            Debug.Log($"[StressLab] {report.Verdict}: {_lastReportPath}");
        }

        /// <summary>
        /// A continuous metric that produced no samples can never be a pass. Silence is not the same as
        /// health, and a dead probe reporting zero is exactly how a green run hides a broken one. Metrics
        /// that only fire on an exceptional event opt out: for those, quiet is the good outcome and
        /// demanding a sample would fail every healthy run.
        /// </summary>
        private StressVerdict Judge(bool complete, List<StressAgentReport> clients, out string note)
        {
            note = string.Empty;
            if (!complete)
                return StressVerdict.Incomplete;

            foreach (StressMetricResult metric in AllMetrics(clients))
            {
                if (!metric.IsSilent)
                    continue;

                note = $"Continuous metric \"{metric.Key}\" never reported a sample.";
                return StressVerdict.MeasurementInvalid;
            }

            foreach (StressMetricResult metric in AllMetrics(clients))
            {
                if (!metric.ExceedsGate)
                    continue;

                note = $"Metric \"{metric.Key}\" peaked at {metric.PeakValue:0.###}, " +
                       $"limit {metric.Gate:0.###}.";
                return StressVerdict.Failed;
            }

            float worstFrame = clients.Count > 0 ? clients.Max(c => c.PeakFrameP95Ms) : float.MaxValue;
            long worstGc = clients.Count > 0 ? clients.Max(c => c.PeakGcBytes) : long.MaxValue;
            if (worstFrame >= _profile.FrameBudgetMs || worstGc >= _profile.GcBudgetBytes)
            {
                note = $"Worst client frame p95 {worstFrame:0.0} ms, GC {Bytes(worstGc)}.";
                return StressVerdict.PerformanceLimit;
            }

            return StressVerdict.Passed;
        }

        private IEnumerable<StressMetricResult> AllMetrics(List<StressAgentReport> clients)
        {
            foreach (StressMetricResult metric in _hostMetrics)
                yield return metric;

            foreach (StressAgentReport client in clients)
            {
                if (client.Metrics == null)
                    continue;

                foreach (StressMetricResult metric in client.Metrics)
                    yield return metric;
            }
        }

        private List<StressAgentReport> ReadClientReports()
        {
            List<StressAgentReport> result = new List<StressAgentReport>(_profile.ClientCount);
            if (string.IsNullOrEmpty(_runDirectory) || !Directory.Exists(_runDirectory))
                return result;

            for (int i = 1; i <= _profile.ClientCount; i++)
            {
                string path = Path.Combine(_runDirectory, $"client-{i:00}.json");
                if (!File.Exists(path))
                    continue;

                try
                {
                    result.Add(JsonUtility.FromJson<StressAgentReport>(File.ReadAllText(path)));
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"[StressLab] Could not read {path}: {exception.Message}");
                }
            }

            return result;
        }

        private static int RemoteClientCount()
        {
            if (!InstanceFinder.IsServerStarted || InstanceFinder.ServerManager == null)
                return 0;

            int count = InstanceFinder.ServerManager.Clients.Count;
            // A host is also a client. Subtract it only once FishNet has actually registered it.
            if (InstanceFinder.IsClientStarted && InstanceFinder.ClientManager != null)
            {
                int localId = InstanceFinder.ClientManager.Connection.ClientId;
                if (InstanceFinder.ServerManager.Clients.ContainsKey(localId))
                    count--;
            }

            return Mathf.Max(0, count);
        }

        private int AliveProcessCount()
        {
            int alive = 0;
            foreach (Process process in _clients)
            {
                try
                {
                    if (process != null && !process.HasExited)
                        alive++;
                }
                catch (Exception)
                {
                    // Exited between the read and the check.
                }
            }

            return alive;
        }

        private static string Quote(string value) => $"\"{value.Replace("\"", "\\\"")}\"";

        private static string Number(float value) =>
            value.ToString("0.####", CultureInfo.InvariantCulture);

        private static string Bytes(float bytes)
        {
            if (bytes >= 1024f * 1024f)
                return $"{bytes / (1024f * 1024f):0.00} MB";
            return bytes >= 1024f ? $"{bytes / 1024f:0.0} KB" : $"{bytes:0} B";
        }
    }
}
