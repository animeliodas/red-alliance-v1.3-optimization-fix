using System;
using System.Collections;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RedAllianceOptimizationFix
{
    // Performance fix pack for Red Alliance v1.3 (the legacy patch).
    //
    // Fixes the progressive freezes that build up with every level load (immortal GC-forcing
    // stats threads + per-frame tonemapping LUT rebuild) and ships a set of small CPU
    // optimizations for weaker machines. Everything is a Harmony patch — not a byte of the
    // game's own files is modified — and every fix can be disabled individually in
    // BepInEx/config/redalliance.optimizationfix.cfg.
    //
    // Verified on v1.3: 100+ level restarts plus a full playthrough with zero freezes
    // (fps=101, p99=10.8ms, gc/s=1.0 steady; before the fix: p99=331ms after 10 restarts
    // and one extra forced full GC per second for every level load).
    [BepInPlugin(GUID, "Red Alliance v1.3 Optimization Fix", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        public const string GUID = "redalliance.optimizationfix";

        internal new static ManualLogSource Logger;

        private ConfigEntry<bool> _tonemappingLutFix;
        private ConfigEntry<bool> _playerGraphThreadFix;
        private ConfigEntry<bool> _materialSweep;
        private ConfigEntry<int> _materialSweepDelayFrames;
        private ConfigEntry<bool> _consoleLogLeakFix;
        private ConfigEntry<bool> _aggressiveGcOnLoad;
        private ConfigEntry<bool> _disposeOrphanSteamCallbacks;
        private ConfigEntry<bool> _disableGuiLayoutPass;

        private bool _devConsoleUnsubscribed;

        // Cached references to current NetworkManager's Steam callbacks. We hold these alive
        // ourselves to prevent finalizer races, and Dispose them explicitly when a new
        // NetworkManager creates fresh ones. This eliminates pinned-GCHandle accumulation
        // that fragments the Mono heap across Transfer-mode restarts.
        internal static IDisposable s_prevOverlayCallback;
        internal static IDisposable s_prevPlayerCountCallback;
        internal static int s_steamCallbackDisposeCount;

        private void Awake()
        {
            Logger = base.Logger;

            // --- Freeze fixes ---
            _tonemappingLutFix = Config.Bind(
                "FreezeFix", "TonemappingLutFix", true,
                "TonemappingColorGrading.OnRenderImage regenerates its LUT every frame in fastMode " +
                "(Create1DLut never assigns m_LutTex, so the 'm_LutTex == null' rebuild check stays " +
                "true forever): a Color[] allocation + SetPixels + GPU upload per frame, ~10MB of " +
                "managed churn per thousand frames, driving Boehm GC to 10+ collections/sec. " +
                "Install a marker texture after UpdateLut so the LUT is only rebuilt when dirty.");
            if (_tonemappingLutFix.Value)
                InstallPatch(typeof(TonemappingLutFixPatch), "lutfix",
                    "TonemappingColorGrading.UpdateLut (per-frame LUT rebuild stopped)");

            _playerGraphThreadFix = Config.Bind(
                "FreezeFix", "PlayerGraphThreadFix", true,
                "PlayerGraphScript.Start spawns 'new Thread(Count)' whose body is an infinite loop " +
                "calling GC.GetTotalMemory(forceFullCollection: TRUE) every second - a forced full " +
                "blocking GC. The thread has no exit condition and outlives its GameObject, and the " +
                "stats canvas is recreated on every level load, so each restart permanently adds one " +
                "more GC-forcing thread (gc/s grows ~1 per restart; the game stutters after 20-30 " +
                "loads). Replace the loop: generation-tagged so superseded threads exit, and the " +
                "memory stat is read without forcing a collection.");
            if (_playerGraphThreadFix.Value)
                InstallPatch(typeof(PlayerGraphThreadFixPatch), "graphfix",
                    "PlayerGraphScript.Count (immortal GC-forcing threads fixed)");

            // --- Leak fixes ---
            _materialSweep = Config.Bind(
                "LeakFix", "PostEffectMaterialSweep", true,
                "Sweep orphan post-effect materials after every scene load. Fixes the " +
                "+4-materials-per-restart leak caused by PostEffectBaseNew / GlobalFog / " +
                "Vignetting / NoiseAndGrain / ColorCorrectionCurves / Antialiasing scripts " +
                "flagging their materials DontUnloadUnusedAsset without an OnDisable cleanup.");
            _materialSweepDelayFrames = Config.Bind(
                "LeakFix", "MaterialSweepDelayFrames", 2,
                "How many frames to wait after sceneLoaded before sweeping. " +
                "Lets the new scene's Awake/Start run so live materials are referenced.");
            _consoleLogLeakFix = Config.Bind(
                "LeakFix", "UnsubscribeDevConsoleLog", true,
                "Unsubscribe DeveloperConsoleScript.HandleLog from Application.logMessageReceived " +
                "and clear its consoleMessages list on every scene load. Eliminates a growing " +
                "static list that accumulates ~6 Debug.Log messages per restart.");
            _aggressiveGcOnLoad = Config.Bind(
                "LeakFix", "AggressiveGCOnLoad", true,
                "After each scene load, force a full GC + WaitForPendingFinalizers + a second GC. " +
                "The game's own LoadLevel calls GC.Collect but not WaitForPendingFinalizers, so " +
                "orphaned objects with finalizers (Steam Callback<T>, IDisposables) may persist " +
                "in pinned state across restarts and fragment the Mono heap, increasing GC " +
                "frequency over time. This forces the cleanup synchronously.");
            _disposeOrphanSteamCallbacks = Config.Bind(
                "LeakFix", "DisposeOrphanSteamCallbacks", true,
                "Hook NetworkManager.OnEnable to explicitly Dispose the previous NetworkManager's " +
                "Steam Callback<T> objects when a new NetworkManager replaces it. The game itself " +
                "relies on Mono's finalizer to clean these up, but on a fragmented heap the " +
                "finalizer can lag, leaving pinned GCHandles that further fragment the heap and " +
                "accelerate GC frequency. Explicit disposal eliminates this source of leakage.");
            if (_disposeOrphanSteamCallbacks.Value)
                InstallPatch(typeof(NetworkManagerSteamCallbackPatch), "steamfix",
                    "NetworkManager.OnEnable (orphan Steam callback disposal)");

            // --- CPU optimizations ---
            var ropeOpt = Config.Bind(
                "Optimizations", "SkipOffscreenRopes", true,
                "Skip LineRendererRopeScript's per-frame catenary recomputation while the rope's " +
                "LineRenderer is not visible to any camera. Wind animation is a continuous function " +
                "of time, so ropes re-entering view continue seamlessly. Purely visual script. " +
                "Measured: 14-21us/frame per rope -> 1.1us.");
            if (ropeOpt.Value)
                InstallPatch(typeof(RopeVisibilityPatch), "ropefix",
                    "LineRendererRopeScript.GenerateRope (offscreen skip)");

            var waterOpt = Config.Bind(
                "Optimizations", "PatchWaterPhysics", true,
                "Replace WaterPhysicsScript.FloatObjects with an alloc-free, O(N) version. " +
                "The original uses LINQ ElementAt(i) which is O(N²) and allocates per call. " +
                "Measured: 1005us/physics tick -> 296us. Float behaviour is identical.");
            if (waterOpt.Value)
                InstallPatch(typeof(WaterPhysicsFloatObjectsPatch), "waterfix",
                    "WaterPhysicsScript.FloatObjects (O(N²) -> O(N))");

            var alertInterval = Config.Bind(
                "Optimizations", "AlertCheckFrameInterval", 2,
                "OnEnemyKilledAllertEnemiesScript polls its entire NPC array every frame " +
                "(distance checks per NPC, ~258us/frame measured in combat) waiting for an alert " +
                "condition. Run the poll every Nth frame instead, staggered per instance. " +
                "Worst-case extra reaction latency at N=2 is one frame (~10-20ms) - imperceptible. " +
                "1 disables throttling.");
            if (alertInterval.Value > 1)
            {
                AlertCheckThrottlePatch.Interval = alertInterval.Value;
                InstallPatch(typeof(AlertCheckThrottlePatch), "alertfix",
                    $"OnEnemyKilledAllertEnemiesScript.Update (poll every {alertInterval.Value} frames)");
            }

            _disableGuiLayoutPass = Config.Bind(
                "Optimizations", "DisableGUILayoutPass", true,
                "Legacy IMGUI calls every OnGUI twice per frame (Layout + Repaint) and allocates " +
                "an Event object per pass (~1KB/call measured on PlayerGraphScript alone). " +
                "PlayerGraphScript and CrosshairScript only use direct GUI.* calls with explicit " +
                "Rects - the Layout pass is pure waste for them. Set useGUILayout=false on those " +
                "components after each scene load. FadeScript and SceneManagerScript are excluded: " +
                "disabling their Layout pass stopped the loading-screen progress bar and the " +
                "'press any key' prompt from rendering, and their OnGUI cost is negligible.");

            SceneManager.sceneLoaded += OnSceneLoaded;

            Logger.LogInfo("Red Alliance v1.3 Optimization Fix loaded.");
        }

        private void InstallPatch(Type patchType, string tag, string what)
        {
            try
            {
                var harmony = new Harmony(GUID + "." + tag);
                harmony.PatchAll(patchType);
                Logger.LogInfo($"[{tag}] Patched {what}.");
            }
            catch (Exception e)
            {
                Logger.LogError($"[{tag}] Failed to patch: " + e);
            }
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Single) return;

            if (_consoleLogLeakFix.Value)
                ApplyDevConsoleLogLeakFix();

            if (_aggressiveGcOnLoad.Value)
                ApplyAggressiveGC();

            // Don't touch early-startup scenes: anything we sweep here can take the loading
            // screen / main menu transition down before the player ever sees gameplay.
            bool earlyScene =
                scene.name == "start_screen" ||
                scene.name == "object_pool" ||
                scene.name == "main_menu" ||
                scene.name == "credits";
            if (!earlyScene && _materialSweep.Value)
                StartCoroutine(SweepAfterLoad(scene.name));

            if (_disableGuiLayoutPass.Value)
                StartCoroutine(DisableGuiLayoutAfterLoad());
        }

        // Turn off the IMGUI Layout pass on OnGUI scripts that only use direct GUI.* calls.
        // Halves their OnGUI invocations and removes the per-pass Event allocation. Runs a few
        // frames after load so the scene's singletons exist.
        private IEnumerator DisableGuiLayoutAfterLoad()
        {
            for (int i = 0; i < 5; i++) yield return null;
            int n = 0;
            try
            {
                var graph = FindObjectOfType<PlayerGraphScript>();
                if ((bool)graph && graph.useGUILayout) { graph.useGUILayout = false; n++; }
                var cross = FindObjectOfType<CrosshairScript>();
                if ((bool)cross && cross.useGUILayout) { cross.useGUILayout = false; n++; }
            }
            catch (Exception e)
            {
                Logger.LogError("[guifix] failed: " + e);
            }
            if (n > 0) Logger.LogDebug($"[guifix] disabled GUI layout pass on {n} component(s).");
        }

        private void ApplyAggressiveGC()
        {
            try
            {
                long beforeMb = GC.GetTotalMemory(false) / (1024L * 1024L);
                int beforeGc = GC.CollectionCount(0);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Resources.UnloadUnusedAssets();
                sw.Stop();
                long afterMb = GC.GetTotalMemory(false) / (1024L * 1024L);
                int afterGc = GC.CollectionCount(0);
                Logger.LogDebug($"[gcfix] {sw.ElapsedMilliseconds}ms  mono {beforeMb}->{afterMb}MB  gc+={afterGc - beforeGc}");
            }
            catch (Exception e)
            {
                Logger.LogError("Aggressive GC failed: " + e);
            }
        }

        private void ApplyDevConsoleLogLeakFix()
        {
            try
            {
                if (!_devConsoleUnsubscribed)
                {
                    // Application.logMessageReceived -= DeveloperConsoleScript.HandleLog
                    // Done once. Static field `invokedConsoleReading` stays true so the game's
                    // own Start() will not re-subscribe.
                    Application.logMessageReceived -= DeveloperConsoleScript.HandleLog;
                    _devConsoleUnsubscribed = true;
                    Logger.LogInfo("[consolefix] HandleLog unsubscribed from Application.logMessageReceived.");
                }

                // Clear the static consoleMessages list every load. Reflection because field is private.
                var f = typeof(DeveloperConsoleScript).GetField("consoleMessages",
                    BindingFlags.Static | BindingFlags.NonPublic);
                if ((object)f != null)
                {
                    var list = f.GetValue(null) as System.Collections.IList;
                    if (list != null && list.Count > 0)
                    {
                        int before = list.Count;
                        list.Clear();
                        Logger.LogDebug($"[consolefix] consoleMessages cleared ({before} entries).");
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogError("Dev console log leak fix failed: " + e);
            }
        }

        private IEnumerator SweepAfterLoad(string sceneName)
        {
            int wait = Math.Max(0, _materialSweepDelayFrames.Value);
            for (int i = 0; i < wait; i++) yield return null;

            int cleared = 0;
            int destroyed = 0;
            try
            {
                int before = Resources.FindObjectsOfTypeAll<Material>().Length;

                var mats = Resources.FindObjectsOfTypeAll<Material>();
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (m == null) continue;
                    if (!IsLeakCandidate(m)) continue;
                    if ((m.hideFlags & HideFlags.DontUnloadUnusedAsset) == 0) continue;
                    m.hideFlags &= ~HideFlags.DontUnloadUnusedAsset;
                    cleared++;
                }

                if (cleared > 0)
                {
                    var op = Resources.UnloadUnusedAssets();
                    while (!op.isDone) yield return null;
                    int after = Resources.FindObjectsOfTypeAll<Material>().Length;
                    destroyed = before - after;
                }
            }
            finally
            {
                if (cleared > 0)
                    Logger.LogDebug($"[leakfix] scene='{sceneName}'  flagged={cleared}  freed={destroyed}");
            }
        }

        // Narrow allowlist — only the post-effect shaders fed through PostEffectBaseNew
        // and similar leak-prone helpers. Other "Hidden/" shaders (decals, particles,
        // skybox, UI internals) are gameplay-critical and must not be touched.
        private static readonly string[] LeakShaderSubstrings = new[]
        {
            "Hidden/ColorCorrectionCurves",
            "Hidden/ColorCorrectionCurvesSimple",
            "Hidden/ColorCorrectionSelective",
            "Hidden/VignettingShader",
            "Hidden/Vignetting",
            "Hidden/SeparableBlur",
            "Hidden/ChromaticAberration",
            "Hidden/NoiseAndGrain",
            "Hidden/FXAAPreset",
            "Hidden/FXAA",
            "Hidden/NFAA",
            "Hidden/SSAA",
            "Hidden/DLAA",
            "Hidden/GlobalFog",
            "Hidden/CameraMotionBlur",
        };

        private static bool IsLeakCandidate(Material m)
        {
            var s = m.shader;
            if (s == null) return false;
            var name = s.name;
            if (string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < LeakShaderSubstrings.Length; i++)
            {
                if (name.IndexOf(LeakShaderSubstrings[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }
    }
}
