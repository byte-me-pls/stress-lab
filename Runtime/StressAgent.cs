using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using FishNet;
using UnityEngine;

namespace StressLab
{
    /// <summary>
    /// Runs one participant in a test. In a headless client process it boots itself from the command
    /// line, joins the host and drives the game's own player; on the Editor host it only installs the
    /// bot. Every process here is a real FishNet connection, so serialization, transport queues and
    /// per-connection fan-out are all included in what gets measured.
    /// </summary>
    [DefaultExecutionOrder(-4900)]
    public sealed class StressAgent : MonoBehaviour
    {
        public const string ClientFlag = "-stresslab-client";
        public const string AddressFlag = "-stresslab-address";
        public const string IndexFlag = "-stresslab-index";
        public const string DurationFlag = "-stresslab-duration";
        public const string LatencyFlag = "-stresslab-latency";
        public const string LossFlag = "-stresslab-loss";
        public const string OutOfOrderFlag = "-stresslab-outoforder";
        public const string ActionFlag = "-stresslab-action";
        public const string ReportFlag = "-stresslab-report";
        public const string StartSignalFlag = "-stresslab-startsignal";
        public const string TraceFlag = "-stresslab-trace";

        private static StressAgent _instance;

        private readonly List<StressMetricResult> _metrics = new List<StressMetricResult>(8);
        private StressProfile _profile;
        private IStressBot _bot;
        private string _address = "127.0.0.1";
        private string _reportPath;
        private string _startSignalPath;
        private int _agentIndex;
        private bool _standalone;
        private bool _joinRequested;
        private bool _attached;
        private bool _wasConnected;
        private bool _reportWritten;
        private bool _measurementRequested;
        private bool _measurementArmed;
        private bool _measurementStarted;
        private float _measurementArmedAt;
        private float _nextAttachAttempt;
        private float _hardDeadline;
        private float _finishAt;

        public static bool IsRunning => _instance != null;
        public static bool MeasurementStarted => _instance != null && _instance._measurementStarted;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _instance = null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void BootstrapStandaloneClient()
        {
            string[] arguments = Environment.GetCommandLineArgs();
            if (!HasFlag(arguments, ClientFlag))
                return;

            // Diagnostic chatter would otherwise allocate a managed stack trace per line and show up as
            // networking GC in the very report meant to measure gameplay. -stresslab-trace puts the
            // traces back when you need to find where a warning is coming from.
            if (!HasFlag(arguments, TraceFlag))
            {
                Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
                Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
            }

            StressProfile profile = StressProfile.Realistic;
            profile.ClientCount = 1;
            profile.DurationSeconds = ReadFloat(arguments, DurationFlag, profile.DurationSeconds);
            profile.OneWayLatencyMs = ReadInt(arguments, LatencyFlag, profile.OneWayLatencyMs);
            profile.PacketLoss = ReadFloat(arguments, LossFlag, profile.PacketLoss);
            profile.OutOfOrder = ReadFloat(arguments, OutOfOrderFlag, profile.OutOfOrder);
            profile.BotActionInterval = ReadFloat(arguments, ActionFlag, profile.BotActionInterval);
            profile.Clamp();

            Create(
                standalone: true,
                ReadString(arguments, AddressFlag, "127.0.0.1"),
                ReadInt(arguments, IndexFlag, 1),
                profile,
                ReadString(arguments, ReportFlag, string.Empty),
                ReadString(arguments, StartSignalFlag, string.Empty));
        }

        /// <summary>Installs the same bot on the Editor host's own player.</summary>
        public static void StartHostAgent(StressProfile profile)
        {
            profile.Clamp();
            Create(standalone: false, "127.0.0.1", 0, profile, string.Empty, string.Empty);
        }

        /// <summary>Host and every signalled client start measuring on one shared edge.</summary>
        public static void BeginMeasurement()
        {
            if (_instance == null)
                return;

            _instance._measurementRequested = true;
            _instance.Arm();
        }

        public static void StopLocal()
        {
            if (_instance != null)
                Destroy(_instance.gameObject);
        }

        /// <summary>Raises the transport's development connection ceiling for over-capacity profiles.</summary>
        public static void AllowRemoteClients(int count)
        {
            if (InstanceFinder.TransportManager == null || InstanceFinder.TransportManager.Transport == null)
                return;

            InstanceFinder.TransportManager.Transport.SetMaximumClients(Mathf.Clamp(count, 1, 15));
        }

        private static void Create(bool standalone, string address, int index,
            StressProfile profile, string reportPath, string startSignalPath)
        {
            if (_instance != null)
                Destroy(_instance.gameObject);

            GameObject root = new GameObject("[Stress Agent]");
            DontDestroyOnLoad(root);
            StressAgent agent = root.AddComponent<StressAgent>();
            agent._standalone = standalone;
            agent._address = string.IsNullOrWhiteSpace(address) ? "127.0.0.1" : address;
            agent._agentIndex = Mathf.Max(0, index);
            agent._profile = profile;
            agent._reportPath = reportPath;
            agent._startSignalPath = startSignalPath;
            agent._hardDeadline = Time.unscaledTime + profile.DurationSeconds + 60f;
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
            Application.runInBackground = true;
        }

        private void Update()
        {
            StressMetrics.EnsureInstalled();
            ApplyNetworkConditions();

            IStressSession session = StressLabSetup.Session;
            if (session != null && session.InSession)
                _wasConnected = true;

            if (_standalone && !_joinRequested && session != null && !session.InSession && !session.IsHost)
            {
                _joinRequested = session.JoinClient(_address);
                if (_joinRequested)
                    Debug.Log($"[StressLab] Agent {_agentIndex} connecting to {_address}.", this);
            }

            if (!_attached && Time.unscaledTime >= _nextAttachAttempt)
            {
                _nextAttachAttempt = Time.unscaledTime + 0.25f;
                TryAttach();
            }

            if (_attached && !_measurementStarted && (_measurementRequested || StartSignalSeen()))
            {
                _measurementRequested = true;
                Arm();
            }

            // One frame between arming and starting, so the bot's own setup allocations land before the
            // counters are cleared and cannot be billed to gameplay.
            if (_measurementArmed && !_measurementStarted &&
                Time.unscaledTime - _measurementArmedAt >= 0.35f)
                StartMeasurement();

            if (_attached && _finishAt > 0f && Time.unscaledTime >= _finishAt)
            {
                Finish();
                return;
            }

            if (_standalone && Time.unscaledTime >= _hardDeadline)
            {
                Debug.LogError($"[StressLab] Agent {_agentIndex} never got a player; giving up.", this);
                Application.Quit(2);
            }
        }

        private bool StartSignalSeen() =>
            _standalone && (string.IsNullOrWhiteSpace(_startSignalPath) || File.Exists(_startSignalPath));

        private void TryAttach()
        {
            if (StressLabSetup.BotFactory == null)
                return;

            _bot ??= StressLabSetup.BotFactory();
            if (_bot == null || !_bot.TryAttach(_agentIndex, _profile))
                return;

            _attached = true;
            Debug.Log(
                $"[StressLab] Agent {_agentIndex} ready: {_profile.DurationSeconds:0}s, " +
                $"{_profile.OneWayLatencyMs}ms one way, {_profile.PacketLoss * 100f:0.0}% loss.", this);
        }

        private void Arm()
        {
            if (_measurementArmed || _measurementStarted || !_attached)
                return;

            _measurementArmed = true;
            _measurementArmedAt = Time.unscaledTime;
        }

        private void StartMeasurement()
        {
            if (_measurementStarted || !_attached || _bot == null)
                return;

            _measurementStarted = true;
            StressMetrics.BeginRun();
            _bot.BeginMeasurement();
            _finishAt = Time.unscaledTime + _profile.DurationSeconds;
        }

        private void Finish()
        {
            WriteReport();
            StressPeaks peaks = StressMetrics.Peaks;
            Debug.Log(
                $"[StressLab] Agent {_agentIndex}: frame-p95={peaks.FrameP95Ms:0.0}ms, " +
                $"GC={peaks.GcBytes}B, RTT={peaks.RttMs:0}ms, " +
                $"in={peaks.InboundBytesPerSecond:0}B/s, out={peaks.OutboundBytesPerSecond:0}B/s.",
                this);

            if (_standalone)
                Application.Quit(0);
            else
                StopLocal();
        }

        private void WriteReport()
        {
            _reportWritten = true;
            if (string.IsNullOrWhiteSpace(_reportPath))
                return;

            try
            {
                string directory = Path.GetDirectoryName(_reportPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                StressPeaks peaks = StressMetrics.Peaks;
                StressMetrics.CopyResults(_metrics);
                StressAgentReport report = new StressAgentReport
                {
                    AgentIndex = _agentIndex,
                    // Application.Quit can move FishNet to Stopping before this runs. Connected means the
                    // process did connect during the run, not that the transport is still up right now.
                    Connected = _wasConnected,
                    ElapsedSeconds = _bot != null ? _bot.ElapsedSeconds : 0f,
                    PeakFrameP95Ms = peaks.FrameP95Ms,
                    PeakGcBytes = peaks.GcBytes,
                    PeakRttMs = peaks.RttMs,
                    PeakInboundBytesPerSecond = peaks.InboundBytesPerSecond,
                    PeakOutboundBytesPerSecond = peaks.OutboundBytesPerSecond,
                    Metrics = _metrics.ToArray()
                };
                File.WriteAllText(_reportPath, JsonUtility.ToJson(report, true));
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    $"[StressLab] Agent {_agentIndex} could not write its report: {exception.Message}", this);
                _reportPath = string.Empty;
            }
        }

        private void ApplyNetworkConditions()
        {
            if (InstanceFinder.TransportManager == null)
                return;

            var simulator = InstanceFinder.TransportManager.LatencySimulator;
            if (simulator == null)
                return;

            simulator.SetLatency(_profile.OneWayLatencyMs);
            simulator.SetPacketLoss(_profile.PacketLoss);
            simulator.SetOutOfOrder(_profile.OutOfOrder);
            simulator.SetEnabled(
                _profile.OneWayLatencyMs > 0 || _profile.PacketLoss > 0f || _profile.OutOfOrder > 0f);
        }

        private void OnDestroy()
        {
            if (_attached && _measurementStarted && !_reportWritten)
                WriteReport();
            _bot?.Detach();
            if (_instance == this)
                _instance = null;
        }

        private static bool HasFlag(string[] arguments, string name)
        {
            for (int i = 0; i < arguments.Length; i++)
            {
                if (string.Equals(arguments[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string ReadString(string[] arguments, string name, string fallback)
        {
            for (int i = 0; i < arguments.Length - 1; i++)
            {
                if (string.Equals(arguments[i], name, StringComparison.OrdinalIgnoreCase))
                    return arguments[i + 1];
            }

            return fallback;
        }

        private static int ReadInt(string[] arguments, string name, int fallback) =>
            int.TryParse(ReadString(arguments, name, string.Empty), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int value)
                ? value
                : fallback;

        private static float ReadFloat(string[] arguments, string name, float fallback) =>
            float.TryParse(ReadString(arguments, name, string.Empty), NumberStyles.Float,
                CultureInfo.InvariantCulture, out float value)
                ? value
                : fallback;
    }
}
