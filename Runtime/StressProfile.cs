using System;
using UnityEngine;

namespace StressLab
{
    /// <summary>
    /// One test run: an Editor host plus <see cref="ClientCount"/> real client processes, the load they
    /// generate, the network conditions they run under, and the budgets a run has to stay inside.
    /// </summary>
    [Serializable]
    public struct StressProfile
    {
        [Min(1)] public int ClientCount;
        [Min(10f)] public float DurationSeconds;

        [Range(0, 500)] public int OneWayLatencyMs;
        [Range(0f, 0.25f)] public float PacketLoss;
        [Range(0f, 0.25f)] public float OutOfOrder;

        [Min(0)] public int PhysicsProps;
        [Min(0.05f)] public float PropImpulseInterval;
        [Min(0.5f)] public float BotActionInterval;

        [Min(1f)] public float FrameBudgetMs;
        [Min(1024)] public int GcBudgetBytes;

        public int TotalPlayers => ClientCount + 1;

        public void Clamp()
        {
            ClientCount = Mathf.Clamp(ClientCount, 1, 15);
            DurationSeconds = Mathf.Clamp(DurationSeconds, 10f, 900f);
            OneWayLatencyMs = Mathf.Clamp(OneWayLatencyMs, 0, 500);
            PacketLoss = Mathf.Clamp(PacketLoss, 0f, 0.25f);
            OutOfOrder = Mathf.Clamp(OutOfOrder, 0f, 0.25f);
            PhysicsProps = Mathf.Clamp(PhysicsProps, 0, 200);
            PropImpulseInterval = Mathf.Clamp(PropImpulseInterval, 0.05f, 5f);
            BotActionInterval = Mathf.Clamp(BotActionInterval, 0.5f, 60f);
            FrameBudgetMs = Mathf.Clamp(FrameBudgetMs, 1f, 200f);
            GcBudgetBytes = Mathf.Clamp(GcBudgetBytes, 1024, 64 * 1024 * 1024);
        }

        /// <summary>A full lobby on a decent connection. This is the one that has to pass.</summary>
        public static StressProfile Realistic => new StressProfile
        {
            ClientCount = 3,
            DurationSeconds = 90f,
            OneWayLatencyMs = 80,
            PacketLoss = 0.01f,
            OutOfOrder = 0.01f,
            PhysicsProps = 32,
            PropImpulseInterval = 0.35f,
            BotActionInterval = 7f,
            FrameBudgetMs = 33.3f,
            GcBudgetBytes = 64 * 1024
        };

        /// <summary>Twice the intended player count, for headroom.</summary>
        public static StressProfile Saturation => new StressProfile
        {
            ClientCount = 7,
            DurationSeconds = 120f,
            OneWayLatencyMs = 140,
            PacketLoss = 0.03f,
            OutOfOrder = 0.05f,
            PhysicsProps = 72,
            PropImpulseInterval = 0.2f,
            BotActionInterval = 5f,
            FrameBudgetMs = 33.3f,
            GcBudgetBytes = 64 * 1024
        };

        /// <summary>Deliberately past capacity. Expected to fail; the point is where and how.</summary>
        public static StressProfile BreakingPoint => new StressProfile
        {
            ClientCount = 11,
            DurationSeconds = 180f,
            OneWayLatencyMs = 220,
            PacketLoss = 0.08f,
            OutOfOrder = 0.12f,
            PhysicsProps = 140,
            PropImpulseInterval = 0.1f,
            BotActionInterval = 3.5f,
            FrameBudgetMs = 33.3f,
            GcBudgetBytes = 64 * 1024
        };
    }
}
