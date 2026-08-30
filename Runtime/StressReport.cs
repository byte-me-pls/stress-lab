using System;
using UnityEngine;

namespace StressLab
{
    /// <summary>What one named metric did over a whole run.</summary>
    [Serializable]
    public struct StressMetricResult
    {
        public string Key;
        public float PeakPerSecond;
        public float PeakValue;
        public float Gate;
        public bool HasGate;
        public bool ExpectsSamples;

        /// <summary>False means nobody ever reported this metric, which is not the same as "it was fine".</summary>
        public bool HasSamples => PeakPerSecond > 0f;

        /// <summary>A continuous metric that went silent. An event metric staying quiet is good news.</summary>
        public bool IsSilent => ExpectsSamples && !HasSamples;

        public bool ExceedsGate => HasGate && PeakValue > Gate;
    }

    /// <summary>One client process's result, written by that process just before it exits.</summary>
    [Serializable]
    public struct StressAgentReport
    {
        public int AgentIndex;
        public bool Connected;
        public float ElapsedSeconds;
        public float PeakFrameP95Ms;
        public long PeakGcBytes;
        public float PeakRttMs;
        public float PeakInboundBytesPerSecond;
        public float PeakOutboundBytesPerSecond;
        public StressMetricResult[] Metrics;
    }

    public enum StressVerdict
    {
        /// <summary>Clients did not all connect and run the full window, so nothing else means anything.</summary>
        Incomplete,

        /// <summary>A registered metric produced no samples. Green here would be a lie.</summary>
        MeasurementInvalid,

        /// <summary>A gated metric went past its limit.</summary>
        Failed,

        /// <summary>Behaviour held up but the frame or GC budget did not.</summary>
        PerformanceLimit,

        Passed
    }

    /// <summary>The whole run, written by the Editor host. This is the file you read afterwards.</summary>
    [Serializable]
    public sealed class StressSessionReport
    {
        public string CapturedUtc;
        public string Verdict;
        public string Summary;
        public StressProfile Profile;

        public int PeakRemoteClients;
        public int ConnectedClients;
        public int CompletedClients;

        public float HostPeakFrameP95Ms;
        public long HostPeakGcBytes;
        public float HostPeakTrafficBytesPerSecond;

        public StressMetricResult[] HostMetrics;
        public StressAgentReport[] Clients;

        public static string Describe(StressVerdict verdict) => verdict switch
        {
            StressVerdict.Passed => "PASS",
            StressVerdict.PerformanceLimit => "PERFORMANCE_LIMIT",
            StressVerdict.Failed => "FAIL",
            StressVerdict.MeasurementInvalid => "MEASUREMENT_INVALID",
            _ => "INCOMPLETE"
        };
    }
}
