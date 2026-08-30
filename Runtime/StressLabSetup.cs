using System;
using FishNet;
using FishNet.Managing.Scened;
using FishNet.Object;
using UnityEngine;

namespace StressLab
{
    /// <summary>
    /// How the lab starts a host and joins a client. Implement this if your game owns connection setup
    /// (a lobby service, Steam, a custom transport picker); otherwise the FishNet default is enough.
    /// </summary>
    public interface IStressSession
    {
        bool InSession { get; }
        bool IsHost { get; }

        /// <summary>Starts server plus local client and loads the gameplay scene.</summary>
        bool StartHost(string sceneName);

        /// <summary>Connects this process to an already listening host.</summary>
        bool JoinClient(string address);
    }

    /// <summary>
    /// Drives one process's own player through the game's real input path. This is the one piece the
    /// lab cannot write for you: only your game knows what "play normally" means.
    /// </summary>
    public interface IStressBot
    {
        /// <summary>Elapsed measured time, used to prove a client ran the full window.</summary>
        float ElapsedSeconds { get; }

        /// <summary>
        /// Take control of the locally owned player. Return false if it has not spawned yet and the lab
        /// will try again next frame.
        /// </summary>
        bool TryAttach(int agentIndex, in StressProfile profile);

        /// <summary>All processes reach this on the same edge, right after counters are cleared.</summary>
        void BeginMeasurement();

        /// <summary>Hand input back to the player.</summary>
        void Detach();
    }

    /// <summary>Optional extra load: a networked physics object the host spawns and keeps moving.</summary>
    public interface IStressLoad
    {
        NetworkObject Prefab { get; }
        Vector3 Center { get; }
    }

    /// <summary>
    /// Where a game plugs itself into the lab. Register from a
    /// <see cref="RuntimeInitializeOnLoadMethod"/> so both the Editor host and every headless client
    /// pick it up without any scene setup.
    /// </summary>
    public static class StressLabSetup
    {
        private static IStressSession _session;

        /// <summary>Defaults to plain FishNet if the game does not supply one.</summary>
        public static IStressSession Session
        {
            get => _session ??= new FishNetStressSession();
            set => _session = value;
        }

        /// <summary>Required. Without a bot the clients connect and then stand still.</summary>
        public static Func<IStressBot> BotFactory { get; set; }

        /// <summary>Optional physics load source, looked up on the host when a run starts.</summary>
        public static Func<IStressLoad> LoadFactory { get; set; }

        /// <summary>Scene the host loads for a run. Leave empty to stay in the current scene.</summary>
        public static string SceneName { get; set; } = string.Empty;

        /// <summary>Extra command line arguments handed to every client process.</summary>
        public static string ExtraClientArguments { get; set; } = string.Empty;

        public static bool IsConfigured => BotFactory != null;
    }

    /// <summary>Connection handling for projects that drive FishNet directly.</summary>
    public sealed class FishNetStressSession : IStressSession
    {
        public bool InSession =>
            InstanceFinder.ClientManager != null && InstanceFinder.ClientManager.Started;

        public bool IsHost => InstanceFinder.IsServerStarted;

        public bool StartHost(string sceneName)
        {
            if (InstanceFinder.ServerManager == null || InstanceFinder.ClientManager == null)
                return false;

            if (!InstanceFinder.IsServerStarted && !InstanceFinder.ServerManager.StartConnection())
                return false;

            if (!InstanceFinder.ClientManager.Started)
                InstanceFinder.ClientManager.StartConnection();

            if (!string.IsNullOrWhiteSpace(sceneName) && InstanceFinder.SceneManager != null)
                InstanceFinder.SceneManager.LoadGlobalScenes(new SceneLoadData(sceneName));

            return true;
        }

        public bool JoinClient(string address)
        {
            if (InstanceFinder.ClientManager == null || InstanceFinder.ClientManager.Started)
                return false;

            return InstanceFinder.ClientManager.StartConnection(address);
        }
    }
}
