using System.Collections.Generic;
using FishNet;
using FishNet.Object;
using UnityEngine;

namespace StressLab
{
    /// <summary>
    /// Server-side load generator. Spawns copies of the game's physics prefab and keeps nudging them so
    /// NetworkTransform never settles and stops sending. Everything it spawned is despawned on stop.
    /// </summary>
    [DefaultExecutionOrder(19000)]
    public sealed class StressLoad : MonoBehaviour
    {
        private static StressLoad _instance;

        private readonly List<NetworkObject> _spawned = new List<NetworkObject>(200);
        private StressProfile _profile;
        private IStressLoad _source;
        private System.Random _random;
        private float _nextSpawnAttempt;
        private float _nextImpulse;

        public static int SpawnedCount => _instance != null ? _instance._spawned.Count : 0;

        public static void Start(in StressProfile profile)
        {
            Stop();
            if (StressLabSetup.LoadFactory == null || profile.PhysicsProps <= 0)
                return;

            StressProfile clamped = profile;
            clamped.Clamp();

            GameObject root = new GameObject("[Stress Load]");
            DontDestroyOnLoad(root);
            StressLoad load = root.AddComponent<StressLoad>();
            load._profile = clamped;
            load._random = new System.Random(0x57524553);
        }

        public static void Stop()
        {
            if (_instance != null)
                Destroy(_instance.gameObject);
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
        }

        private void Update()
        {
            if (!InstanceFinder.IsServerStarted)
                return;

            if (_spawned.Count == 0 && Time.unscaledTime >= _nextSpawnAttempt)
            {
                _nextSpawnAttempt = Time.unscaledTime + 0.5f;
                TrySpawn();
            }

            if (_spawned.Count == 0 || Time.unscaledTime < _nextImpulse)
                return;

            _nextImpulse = Time.unscaledTime + Mathf.Max(0.05f, _profile.PropImpulseInterval);
            Excite();
        }

        private void TrySpawn()
        {
            // Resolved here rather than at Start: the host loads the gameplay scene after the run
            // begins, so anything the game finds by type does not exist yet when the lab kicks off.
            _source ??= StressLabSetup.LoadFactory?.Invoke();
            if (_source?.Prefab == null || InstanceFinder.ServerManager == null)
                return;

            int count = _profile.PhysicsProps;
            int columns = Mathf.Max(4, Mathf.CeilToInt(Mathf.Sqrt(count)));
            int rows = Mathf.CeilToInt(count / (float)columns);
            const float spacing = 1.15f;

            for (int i = 0; i < count; i++)
            {
                float x = (i % columns - (columns - 1) * 0.5f) * spacing;
                float z = (i / columns - (rows - 1) * 0.5f) * spacing;
                float y = 2.5f + i % 5 * 0.55f;

                NetworkObject instance = Instantiate(
                    _source.Prefab,
                    _source.Center + new Vector3(x, y, z + 8f),
                    Quaternion.Euler(i * 17f, i * 31f, i * 13f));
                instance.name = $"StressProp_{i:000}";
                InstanceFinder.ServerManager.Spawn(instance);
                _spawned.Add(instance);
            }

            _nextImpulse = Time.unscaledTime + 0.25f;
            Debug.Log($"[StressLab] Spawned {_spawned.Count} networked physics props.", this);
        }

        private void Excite()
        {
            for (int i = _spawned.Count - 1; i >= 0; i--)
            {
                NetworkObject networkObject = _spawned[i];
                if (networkObject == null)
                {
                    _spawned.RemoveAt(i);
                    continue;
                }

                Rigidbody body = networkObject.GetComponent<Rigidbody>();
                if (body == null || body.isKinematic)
                    continue;

                float phase = Time.unscaledTime * 1.7f + i * 0.37f;
                body.linearVelocity = new Vector3(
                    Mathf.Sin(phase) * 3.5f + (float)(_random.NextDouble() * 2d - 1d),
                    2.2f + i % 4 * 0.35f,
                    Mathf.Cos(phase * 0.83f) * 3.5f + (float)(_random.NextDouble() * 2d - 1d));
                body.angularVelocity = new Vector3(
                    Mathf.Sin(phase * 0.7f),
                    Mathf.Cos(phase),
                    Mathf.Sin(phase * 1.3f)) * 5f;
                body.WakeUp();
            }
        }

        private void OnDestroy()
        {
            if (InstanceFinder.IsServerStarted && InstanceFinder.ServerManager != null)
            {
                for (int i = _spawned.Count - 1; i >= 0; i--)
                {
                    NetworkObject networkObject = _spawned[i];
                    if (networkObject != null && networkObject.IsSpawned)
                        InstanceFinder.ServerManager.Despawn(networkObject);
                }
            }

            _spawned.Clear();
            if (_instance == this)
                _instance = null;
        }
    }
}
