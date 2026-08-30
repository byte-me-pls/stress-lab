using System;
using System.Collections.Generic;
using FishNet;
using FishNet.Component.Utility;
using FishNet.Managing;
using FishNet.Transporting;
using FishNet.Transporting.Multipass;
using Unity.Profiling;
using UnityEngine;

namespace StressLab
{
    /// <summary>One point on the timeline. Byte figures are one-second rolling totals.</summary>
    [Serializable]
    public struct StressSnapshot
    {
        public double CapturedAt;
        public bool ClientStarted;
        public bool ServerStarted;
        public string TransportName;
        public uint Tick;
        public ushort TickRate;

        public float RttMs;
        public float RttJitterMs;
        public float RttP95Ms;
        public float PacketLossPercent;
        public bool PacketLossSupported;

        public float FrameMs;
        public float FrameP95Ms;
        public float FramesPerSecond;
        public float PhysicsMs;
        public long GcAllocatedBytes;

        public float TickIntervalMs;
        public float TickJitterMs;
        public float TickBurstsPerSecond;

        public float ClientInboundBytesPerSecond;
        public float ClientOutboundBytesPerSecond;
        public float ServerInboundBytesPerSecond;
        public float ServerOutboundBytesPerSecond;

        public bool IsHost => ClientStarted && ServerStarted;
        public bool IsConnected => ClientStarted || ServerStarted;
    }

    /// <summary>Worst values seen since the last <see cref="StressMetrics.BeginRun"/>.</summary>
    [Serializable]
    public struct StressPeaks
    {
        public float FrameP95Ms;
        public long GcBytes;
        public float RttMs;
        public float InboundBytesPerSecond;
        public float OutboundBytesPerSecond;
        public float ServerTrafficBytesPerSecond;
    }

    /// <summary>
    /// A game-specific number for the lab to watch. Take a handle once at startup and report into it;
    /// the handle holds the channel, so reporting from a per-frame path costs no dictionary lookup.
    /// </summary>
    public readonly struct StressMetricHandle
    {
        internal readonly StressMetrics.Channel Target;

        internal StressMetricHandle(StressMetrics.Channel target) => Target = target;

        public bool IsValid => Target != null;

        public void Report(float value) => StressMetrics.ReportInternal(Target, value);
    }

    /// <summary>
    /// Samples FishNet and the Unity profiler while a test runs, and holds whatever extra numbers the
    /// game registers. Editor and development builds only; it never touches simulation state.
    /// </summary>
    [DefaultExecutionOrder(20000)]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(NetworkManager))]
    public sealed class StressMetrics : MonoBehaviour
    {
        internal sealed class Channel
        {
            public string Key;
            public float Gate;
            public bool HasGate;
            public bool ExpectsSamples = true;

            public int WindowCount;
            public float WindowMax;

            public float LastPerSecond;
            public float LastMax;

            public float RunPeakPerSecond;
            public float RunPeakValue;
        }

        private const int HistoryCapacity = 600;
        private const int FrameWindow = 180;
        private const int PingWindow = 64;
        private const float CaptureInterval = 0.1f;

        private static readonly StressSnapshot[] History = new StressSnapshot[HistoryCapacity];
        private static readonly float[] FrameSamples = new float[FrameWindow];
        private static readonly float[] PingSamples = new float[PingWindow];
        private static readonly float[] PercentileScratch = new float[FrameWindow];
        private static readonly List<Channel> Channels = new List<Channel>(8);
        private static readonly Dictionary<string, Channel> ChannelsByKey =
            new Dictionary<string, Channel>(8, StringComparer.Ordinal);

        private static int _historyStart;
        private static int _historyCount;
        private static int _historyVersion;
        private static int _frameIndex;
        private static int _frameCount;
        private static int _pingIndex;
        private static int _pingCount;

        public static bool HasData => _historyCount > 0;
        public static int HistoryVersion => _historyVersion;
        public static StressSnapshot Latest { get; private set; }
        public static StressPeaks Peaks { get; private set; }
        public static int MetricCount => Channels.Count;

        private NetworkManager _networkManager;
        private BandwidthDisplay _bandwidthDisplay;
        private bool _bound;
        private double _lastTickAt;
        private double _lastCaptureAt;
        private float _tickIntervalMs;
        private float _tickJitterMs;
        private int _tickBurstCount;
        private float _latestRttMs;
        private ProfilerRecorder _gcRecorder;
        private ProfilerRecorder _physicsRecorder;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            _historyStart = 0;
            _historyCount = 0;
            _historyVersion = 0;
            _frameIndex = 0;
            _frameCount = 0;
            _pingIndex = 0;
            _pingCount = 0;
            Latest = default;
            Peaks = default;
            Channels.Clear();
            ChannelsByKey.Clear();
            Array.Clear(FrameSamples, 0, FrameSamples.Length);
            Array.Clear(PingSamples, 0, PingSamples.Length);
        }

        /// <summary>Adds the probe to the active NetworkManager if it is not there yet.</summary>
        public static bool EnsureInstalled()
        {
            NetworkManager manager = InstanceFinder.NetworkManager;
            if (manager == null)
                return false;

            if (manager.GetComponent<StressMetrics>() == null)
                manager.gameObject.AddComponent<StressMetrics>();
            return true;
        }

        /// <summary>
        /// Declares a metric. Pass a maximum to make it a pass/fail gate, or leave it out to record only.
        /// Calling this again with the same key returns the same channel.
        /// </summary>
        /// <param name="expectSamples">
        /// True for something sampled continuously while the game runs: silence there means the probe
        /// died and the run cannot be trusted. False for a metric that only fires when something goes
        /// wrong - a rejected move, a dropped snapshot - where never firing is the good outcome.
        /// </param>
        public static StressMetricHandle Track(string key, float maximum = float.NaN,
            bool expectSamples = true)
        {
            if (string.IsNullOrWhiteSpace(key))
                return default;

            if (!ChannelsByKey.TryGetValue(key, out Channel channel))
            {
                channel = new Channel { Key = key };
                ChannelsByKey.Add(key, channel);
                Channels.Add(channel);
            }

            if (!float.IsNaN(maximum))
            {
                channel.Gate = maximum;
                channel.HasGate = true;
            }

            channel.ExpectsSamples = expectSamples;
            return new StressMetricHandle(channel);
        }

        /// <summary>
        /// Reports by key. Unlike <see cref="Track"/> this never changes how a metric is declared, so a
        /// per-event call site cannot quietly undo an expectSamples:false registration.
        /// </summary>
        public static void Report(string key, float value)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            if (!ChannelsByKey.TryGetValue(key, out Channel channel))
            {
                channel = new Channel { Key = key };
                ChannelsByKey.Add(key, channel);
                Channels.Add(channel);
            }

            ReportInternal(channel, value);
        }

        internal static void ReportInternal(Channel channel, float value)
        {
            if (channel == null)
                return;

            value = Mathf.Max(0f, value);
            channel.WindowCount++;
            channel.WindowMax = Mathf.Max(channel.WindowMax, value);
        }

        /// <summary>Clears history and every peak. Call once, on the frame measurement starts.</summary>
        public static void BeginRun()
        {
            _historyStart = 0;
            _historyCount = 0;
            _historyVersion++;
            Latest = default;
            Peaks = default;
            for (int i = 0; i < Channels.Count; i++)
            {
                Channel channel = Channels[i];
                channel.RunPeakPerSecond = 0f;
                channel.RunPeakValue = 0f;
                channel.LastPerSecond = 0f;
                channel.LastMax = 0f;
                ResetWindow(channel);
            }
        }

        public static void CopyResults(List<StressMetricResult> destination)
        {
            if (destination == null)
                throw new ArgumentNullException(nameof(destination));

            destination.Clear();
            for (int i = 0; i < Channels.Count; i++)
            {
                Channel channel = Channels[i];
                destination.Add(new StressMetricResult
                {
                    Key = channel.Key,
                    PeakPerSecond = channel.RunPeakPerSecond,
                    PeakValue = channel.RunPeakValue,
                    Gate = channel.Gate,
                    HasGate = channel.HasGate,
                    ExpectsSamples = channel.ExpectsSamples
                });
            }
        }

        public static StressMetricResult[] Results()
        {
            List<StressMetricResult> buffer = new List<StressMetricResult>(Channels.Count);
            CopyResults(buffer);
            return buffer.ToArray();
        }

        /// <summary>The latest window for one metric, for live display.</summary>
        public static bool TryGetLive(int index, out string key, out float perSecond, out float maximum)
        {
            key = null;
            perSecond = 0f;
            maximum = 0f;
            if (index < 0 || index >= Channels.Count)
                return false;

            Channel channel = Channels[index];
            key = channel.Key;
            perSecond = channel.LastPerSecond;
            maximum = channel.LastMax;
            return true;
        }

        public static void CopyHistory(List<StressSnapshot> destination)
        {
            if (destination == null)
                throw new ArgumentNullException(nameof(destination));

            destination.Clear();
            if (destination.Capacity < _historyCount)
                destination.Capacity = _historyCount;
            for (int i = 0; i < _historyCount; i++)
                destination.Add(History[(_historyStart + i) % History.Length]);
        }

        private void Awake()
        {
#if !UNITY_EDITOR && !DEVELOPMENT_BUILD
            enabled = false;
            return;
#else
            _networkManager = GetComponent<NetworkManager>();
            _bandwidthDisplay = GetComponent<BandwidthDisplay>();
            if (_bandwidthDisplay == null)
                _bandwidthDisplay = gameObject.AddComponent<BandwidthDisplay>();
            StartRecorders();
#endif
        }

        private void Start()
        {
            if (_bandwidthDisplay != null)
            {
                _bandwidthDisplay.SetShowIncoming(false);
                _bandwidthDisplay.SetShowOutgoing(false);
                _bandwidthDisplay.SetSecondsAveraged(1);
            }

            TryBind();
        }

        private void OnEnable()
        {
            if (!_gcRecorder.Valid && !_physicsRecorder.Valid)
                StartRecorders();
            TryBind();
        }

        private void OnDisable()
        {
            Unbind();
            DisposeRecorders();
        }

        private void OnDestroy()
        {
            Unbind();
            DisposeRecorders();
        }

        private void Update()
        {
            if (!_bound)
                TryBind();

            float frameMs = Time.unscaledDeltaTime * 1000f;
            FrameSamples[_frameIndex] = frameMs;
            _frameIndex = (_frameIndex + 1) % FrameSamples.Length;
            _frameCount = Mathf.Min(_frameCount + 1, FrameSamples.Length);

            double now = Time.realtimeSinceStartupAsDouble;
            if (now - _lastCaptureAt < CaptureInterval)
                return;

            float windowSeconds = _lastCaptureAt > 0d
                ? Mathf.Max((float)(now - _lastCaptureAt), 0.001f)
                : CaptureInterval;
            _lastCaptureAt = now;
            Capture(now, frameMs, windowSeconds);
        }

        private void TryBind()
        {
            if (_bound || _networkManager == null || _networkManager.TimeManager == null)
                return;

            _networkManager.TimeManager.OnTick += TimeManager_OnTick;
            _networkManager.TimeManager.OnRoundTripTimeUpdated += TimeManager_OnRoundTripTimeUpdated;
            _latestRttMs = _networkManager.TimeManager.RoundTripTime;
            _bound = true;
        }

        private void Unbind()
        {
            if (!_bound || _networkManager == null || _networkManager.TimeManager == null)
                return;

            _networkManager.TimeManager.OnTick -= TimeManager_OnTick;
            _networkManager.TimeManager.OnRoundTripTimeUpdated -= TimeManager_OnRoundTripTimeUpdated;
            _bound = false;
        }

        private void TimeManager_OnRoundTripTimeUpdated(long rtt)
        {
            _latestRttMs = Mathf.Max(0f, rtt);
            PingSamples[_pingIndex] = _latestRttMs;
            _pingIndex = (_pingIndex + 1) % PingSamples.Length;
            _pingCount = Mathf.Min(_pingCount + 1, PingSamples.Length);
        }

        private void TimeManager_OnTick()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (_lastTickAt > 0d)
            {
                float expectedMs = (float)(_networkManager.TimeManager.TickDelta * 1000d);
                _tickIntervalMs = (float)((now - _lastTickAt) * 1000d);
                float deviation = Mathf.Abs(_tickIntervalMs - expectedMs);
                _tickJitterMs = Mathf.Lerp(_tickJitterMs, deviation, 0.12f);
                if (_tickIntervalMs < expectedMs * 0.25f || _tickIntervalMs > expectedMs * 1.75f)
                    _tickBurstCount++;
            }

            _lastTickAt = now;
        }

        private void Capture(double now, float frameMs, float windowSeconds)
        {
            bool clientStarted = _networkManager != null && _networkManager.ClientManager != null &&
                                 _networkManager.ClientManager.Started;
            bool serverStarted = _networkManager != null && _networkManager.ServerManager != null &&
                                 _networkManager.ServerManager.Started;

            Transport transport = GetActiveTransport(clientStarted, serverStarted);
            bool lossSupported = SupportsPacketLoss(transport);

            float clientIn = 0f;
            float clientOut = 0f;
            float serverIn = 0f;
            float serverOut = 0f;
            if (_bandwidthDisplay != null)
            {
                BandwidthDisplay.InOutAverage client = _bandwidthDisplay.ClientAverages;
                BandwidthDisplay.InOutAverage server = _bandwidthDisplay.ServerAverages;
                if (client != null)
                {
                    clientIn = client.GetTotal(true);
                    clientOut = client.GetTotal(false);
                }

                if (server != null)
                {
                    serverIn = server.GetTotal(true);
                    serverOut = server.GetTotal(false);
                }
            }

            StressSnapshot snapshot = new StressSnapshot
            {
                CapturedAt = now,
                ClientStarted = clientStarted,
                ServerStarted = serverStarted,
                TransportName = transport != null ? transport.GetType().Name : "None",
                Tick = _networkManager != null && _networkManager.TimeManager != null
                    ? _networkManager.TimeManager.Tick
                    : 0u,
                TickRate = _networkManager != null && _networkManager.TimeManager != null
                    ? _networkManager.TimeManager.TickRate
                    : (ushort)0,
                RttMs = _latestRttMs,
                RttJitterMs = CalculateStandardDeviation(PingSamples, _pingCount),
                RttP95Ms = CalculatePercentile(PingSamples, _pingCount, 0.95f),
                PacketLossSupported = lossSupported,
                PacketLossPercent = lossSupported
                    ? Mathf.Max(0f, transport.GetPacketLoss(!clientStarted && serverStarted))
                    : 0f,
                FrameMs = frameMs,
                FrameP95Ms = CalculatePercentile(FrameSamples, _frameCount, 0.95f),
                FramesPerSecond = frameMs > 0.001f ? 1000f / frameMs : 0f,
                PhysicsMs = ReadMilliseconds(_physicsRecorder),
                GcAllocatedBytes = ReadValue(_gcRecorder),
                TickIntervalMs = _tickIntervalMs,
                TickJitterMs = _tickJitterMs,
                TickBurstsPerSecond = _tickBurstCount / windowSeconds,
                ClientInboundBytesPerSecond = clientIn,
                ClientOutboundBytesPerSecond = clientOut,
                ServerInboundBytesPerSecond = serverIn,
                ServerOutboundBytesPerSecond = serverOut
            };

            Latest = snapshot;
            PushHistory(snapshot);
            AccumulatePeaks(snapshot);
            CloseMetricWindows(windowSeconds);
            _tickBurstCount = 0;
        }

        private static void AccumulatePeaks(in StressSnapshot snapshot)
        {
            StressPeaks peaks = Peaks;
            peaks.FrameP95Ms = Mathf.Max(peaks.FrameP95Ms, snapshot.FrameP95Ms);
            peaks.GcBytes = Math.Max(peaks.GcBytes, snapshot.GcAllocatedBytes);
            peaks.RttMs = Mathf.Max(peaks.RttMs, snapshot.RttMs);
            peaks.InboundBytesPerSecond = Mathf.Max(
                peaks.InboundBytesPerSecond, snapshot.ClientInboundBytesPerSecond);
            peaks.OutboundBytesPerSecond = Mathf.Max(
                peaks.OutboundBytesPerSecond, snapshot.ClientOutboundBytesPerSecond);
            peaks.ServerTrafficBytesPerSecond = Mathf.Max(
                peaks.ServerTrafficBytesPerSecond,
                snapshot.ServerInboundBytesPerSecond + snapshot.ServerOutboundBytesPerSecond);
            Peaks = peaks;
        }

        private static void CloseMetricWindows(float windowSeconds)
        {
            for (int i = 0; i < Channels.Count; i++)
            {
                Channel channel = Channels[i];
                channel.LastPerSecond = channel.WindowCount / windowSeconds;
                channel.LastMax = channel.WindowMax;
                channel.RunPeakPerSecond = Mathf.Max(channel.RunPeakPerSecond, channel.LastPerSecond);
                channel.RunPeakValue = Mathf.Max(channel.RunPeakValue, channel.WindowMax);
                ResetWindow(channel);
            }
        }

        private static void ResetWindow(Channel channel)
        {
            channel.WindowCount = 0;
            channel.WindowMax = 0f;
        }

        private Transport GetActiveTransport(bool clientStarted, bool serverStarted)
        {
            if (_networkManager == null || _networkManager.TransportManager == null)
                return null;

            Transport configured = _networkManager.TransportManager.Transport;
            if (!(configured is Multipass multipass))
                return configured;

            IReadOnlyList<Transport> transports = multipass.Transports;
            for (int i = 0; i < transports.Count; i++)
            {
                Transport candidate = transports[i];
                if (candidate != null && clientStarted &&
                    candidate.GetConnectionState(false) == LocalConnectionState.Started)
                    return candidate;
            }

            for (int i = 0; i < transports.Count; i++)
            {
                Transport candidate = transports[i];
                if (candidate != null && serverStarted &&
                    candidate.GetConnectionState(true) == LocalConnectionState.Started)
                    return candidate;
            }

            return configured;
        }

        private static bool SupportsPacketLoss(Transport transport)
        {
            if (transport == null)
                return false;

            var method = transport.GetType().GetMethod(nameof(Transport.GetPacketLoss));
            return method != null && method.DeclaringType != typeof(Transport);
        }

        private void StartRecorders()
        {
            DisposeRecorders();
            try
            {
                _gcRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 15);
            }
            catch (Exception)
            {
                _gcRecorder = default;
            }

            try
            {
                _physicsRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Physics, "Physics.Simulate", 15);
            }
            catch (Exception)
            {
                _physicsRecorder = default;
            }
        }

        private void DisposeRecorders()
        {
            if (_gcRecorder.Valid)
                _gcRecorder.Dispose();
            if (_physicsRecorder.Valid)
                _physicsRecorder.Dispose();
            _gcRecorder = default;
            _physicsRecorder = default;
        }

        private static long ReadValue(ProfilerRecorder recorder) =>
            recorder.Valid ? Math.Max(0L, recorder.LastValue) : 0L;

        private static float ReadMilliseconds(ProfilerRecorder recorder) =>
            recorder.Valid ? Mathf.Max(0f, recorder.LastValue / 1_000_000f) : 0f;

        private static void PushHistory(in StressSnapshot snapshot)
        {
            int index = (_historyStart + _historyCount) % History.Length;
            if (_historyCount == History.Length)
            {
                History[_historyStart] = snapshot;
                _historyStart = (_historyStart + 1) % History.Length;
            }
            else
            {
                History[index] = snapshot;
                _historyCount++;
            }

            _historyVersion++;
        }

        private static float CalculatePercentile(float[] values, int count, float percentile)
        {
            if (count <= 0)
                return 0f;

            int safeCount = Mathf.Min(count, Mathf.Min(values.Length, PercentileScratch.Length));
            Array.Copy(values, PercentileScratch, safeCount);
            Array.Sort(PercentileScratch, 0, safeCount);
            int index = Mathf.Clamp(Mathf.CeilToInt((safeCount - 1) * percentile), 0, safeCount - 1);
            return PercentileScratch[index];
        }

        private static float CalculateStandardDeviation(float[] values, int count)
        {
            if (count <= 1)
                return 0f;

            int safeCount = Mathf.Min(count, values.Length);
            float total = 0f;
            for (int i = 0; i < safeCount; i++)
                total += values[i];
            float mean = total / safeCount;

            float squared = 0f;
            for (int i = 0; i < safeCount; i++)
            {
                float delta = values[i] - mean;
                squared += delta * delta;
            }

            return Mathf.Sqrt(squared / safeCount);
        }
    }
}
