using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace CupheadLanCoop
{
    // Fixed time, no vsync speed-up, no pause on focus loss, lockstep clock instead of real time,
    // deterministic WaitForSeconds, and camera-bounds collider gating for path enemies.
    internal static class Determinism
    {
        sealed class DetWaitForSeconds : CustomYieldInstruction
        {
            readonly DetWaitClock clock;
            public DetWaitForSeconds(float seconds) { clock = new DetWaitClock(seconds); }
            public override bool keepWaiting { get { return clock.Step(Time.deltaTime); } }
        }

        static bool applied;
        static int savedCapture, savedVSync, savedTarget;
        static float savedFixed, savedTimeScale;
        static ConstructorInfo wfsCtor;
        static MethodInfo waitSecondsMethod, checkIfPlayingMethod, waitAudioClipMethod;
        static FieldInfo audioDictField;
        static MethodInfo soundGroupClipLength;
        static PropertyInfo pathEnemyCollider, pathEnemyRenderer;
        static readonly DetAudioWait audioWait = new DetAudioWait();
        static readonly Dictionary<string, float> audioClipLengths = new Dictionary<string, float>();
        static readonly List<DamageReceiver> sortedReceivers = new List<DamageReceiver>();

        public static object WaitSeconds(float seconds)
        {
            if (!Lockstep.Active) return new WaitForSeconds(seconds);
            return new DetWaitForSeconds(seconds);
        }

        public static void ResetAudioWaits()
        {
            audioWait.Reset();
            audioClipLengths.Clear();
        }

        public static bool WaitAudioClip(string key, object coroutine)
        {
            if (!Lockstep.Active) return AudioManager.CheckIfPlaying(key);
            return audioWait.Step(coroutine, GetClipLength(key));
        }

        static float GetClipLength(string key)
        {
            if (string.IsNullOrEmpty(key)) return 0f;
            string low = key.ToLowerInvariant();
            float cached;
            if (audioClipLengths.TryGetValue(low, out cached)) return cached;
            float len = 0f;
            try
            {
                if (audioDictField == null)
                    audioDictField = typeof(AudioManagerComponent).GetField("dict", BindingFlags.Instance | BindingFlags.NonPublic);
                if (audioDictField != null)
                {
                    AudioManagerComponent[] comps = UnityEngine.Object.FindObjectsOfType<AudioManagerComponent>();
                    for (int i = 0; i < comps.Length; i++)
                    {
                        IDictionary dict = audioDictField.GetValue(comps[i]) as IDictionary;
                        if (dict == null || !dict.Contains(low)) continue;
                        object group = dict[low];
                        if (group == null) continue;
                        if (soundGroupClipLength == null)
                            soundGroupClipLength = group.GetType().GetMethod("ClipLength", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (soundGroupClipLength != null)
                        {
                            float l = (float)soundGroupClipLength.Invoke(group, null);
                            if (l > 0f) { len = l; break; }
                        }
                    }
                }
            }
            catch (Exception ex) { CoopPlugin.Log("ClipLength " + low + ": " + ex.Message); }
            audioClipLengths[low] = len;
            return len;
        }

        public static void InstallTranspilers(Harmony h, List<string> missing)
        {
            Transpile(h, missing, AccessTools.Method(typeof(SnowCultLevelSnowball), "newProjectiles"), "SnowCultLevelSnowball.newProjectiles");
            Transpile(h, missing, AccessTools.Method(typeof(DialogueriTween), "Awake"), "DialogueriTween.Awake");
            Transpile(h, missing, AccessTools.Method(typeof(DialogueriTween), "UpdatePercentage"), "DialogueriTween.UpdatePercentage");
            InstallWaitForSeconds(h, missing);
            InstallPathEnemyCollider(h, missing);
            InstallRobotMagnetAudio(h, missing);
            InstallOverlapDamageReceivers(h, missing);
        }

        // AbstractProjectile.FindOverlapScreenDamageReceivers returns a HashSet<DamageReceiver> iterated by
        // Unity InstanceID (which differs across PCs). Sorting deterministically keeps Chaser and Crackshot
        // target tie-breaking identical on both PCs.
        static void InstallOverlapDamageReceivers(Harmony h, List<string> missing)
        {
            MethodInfo m = AccessTools.Method(typeof(AbstractProjectile), "FindOverlapScreenDamageReceivers");
            if (m == null) { missing.Add("AbstractProjectile.FindOverlapScreenDamageReceivers"); return; }
            try
            {
                h.Patch(m, null, new HarmonyMethod(typeof(Determinism).GetMethod("SortOverlapReceiversPostfix", BindingFlags.Static | BindingFlags.NonPublic)), null, null, null);
            }
            catch (Exception ex) { missing.Add("FindOverlapScreenDamageReceivers (" + ex.Message + ")"); }
        }

        static void SortOverlapReceiversPostfix(ref IEnumerable<DamageReceiver> __result)
        {
            if (!Lockstep.Active || __result == null) return;
            sortedReceivers.Clear();
            foreach (DamageReceiver dr in __result)
                if (dr != null) sortedReceivers.Add(dr);
            if (sortedReceivers.Count > 1)
                sortedReceivers.Sort(CompareDamageReceivers);
            __result = sortedReceivers;
        }

        static int CompareDamageReceivers(DamageReceiver a, DamageReceiver b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            Vector3 pa = a.transform.position, pb = b.transform.position;
            int c = pa.x.CompareTo(pb.x);
            if (c != 0) return c;
            c = pa.y.CompareTo(pb.y);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.gameObject.name, b.gameObject.name);
            if (c != 0) return c;
            return a.transform.GetSiblingIndex().CompareTo(b.transform.GetSiblingIndex());
        }

        static void InstallRobotMagnetAudio(Harmony h, List<string> missing)
        {
            checkIfPlayingMethod = typeof(AudioManager).GetMethod("CheckIfPlaying", BindingFlags.Static | BindingFlags.Public, null, new Type[] { typeof(string) }, null);
            waitAudioClipMethod = typeof(Determinism).GetMethod("WaitAudioClip", BindingFlags.Static | BindingFlags.Public);
            MethodInfo target = null;
            foreach (Type nt in typeof(RobotLevelRobotChest).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                if (nt.Name.IndexOf("magnetArmsIntro_cr", StringComparison.Ordinal) >= 0)
                {
                    target = nt.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (target != null) break;
                }
            if (checkIfPlayingMethod == null || waitAudioClipMethod == null || target == null)
            {
                missing.Add("RobotLevelRobotChest.magnetArmsIntro_cr (audio wait)");
                return;
            }
            try
            {
                h.Patch(target, null, null, new HarmonyMethod(typeof(Determinism).GetMethod("AudioCheckTranspiler", BindingFlags.Static | BindingFlags.NonPublic)), null, null);
            }
            catch (Exception ex) { missing.Add("RobotLevelRobotChest.magnetArmsIntro_cr (" + ex.Message + ")"); }
        }

        static IEnumerable<CodeInstruction> AudioCheckTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction inst in instructions)
            {
                if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt) && inst.operand as MethodInfo == checkIfPlayingMethod)
                {
                    CodeInstruction loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    if (inst.labels.Count > 0)
                    {
                        loadThis.labels.AddRange(inst.labels);
                        inst.labels.Clear();
                    }
                    yield return loadThis;
                    inst.opcode = OpCodes.Call;
                    inst.operand = waitAudioClipMethod;
                }
                yield return inst;
            }
        }

        static void InstallWaitForSeconds(Harmony h, List<string> missing)
        {
            wfsCtor = typeof(WaitForSeconds).GetConstructor(new Type[] { typeof(float) });
            waitSecondsMethod = typeof(Determinism).GetMethod("WaitSeconds", BindingFlags.Static | BindingFlags.Public);
            if (wfsCtor == null || waitSecondsMethod == null) { missing.Add("WaitForSeconds transpiler"); return; }
            HarmonyMethod transpiler = new HarmonyMethod(typeof(Determinism).GetMethod("WaitSecondsTranspiler", BindingFlags.Static | BindingFlags.NonPublic));
            int patched = 0;
            foreach (Type t in typeof(PlayerData).Assembly.GetTypes())
            {
                if (t.IsAbstract || t.ContainsGenericParameters || !typeof(IEnumerator).IsAssignableFrom(t)) continue;
                MethodInfo m = t.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (m == null || m.IsAbstract || !UsesWaitForSeconds(m)) continue;
                try { h.Patch(m, null, null, transpiler, null, null); patched++; }
                catch (Exception ex) { missing.Add("WaitForSeconds " + t.Name + ": " + ex.Message); }
            }
            CoopPlugin.Log("Determinismo: WaitForSeconds deterministico su " + patched + " coroutine");
        }

        static bool UsesWaitForSeconds(MethodInfo m)
        {
            MethodBody body;
            try { body = m.GetMethodBody(); } catch { return false; }
            if (body == null) return false;
            byte[] il = body.GetILAsByteArray();
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x73) continue; // OpCodes.Newobj
                try
                {
                    MethodBase target = m.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1));
                    if (target == wfsCtor) return true;
                }
                catch { }
            }
            return false;
        }

        static IEnumerable<CodeInstruction> WaitSecondsTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            for (int idx = 0; idx < list.Count; idx++)
            {
                if (list[idx].opcode == OpCodes.Newobj && (list[idx].operand as ConstructorInfo) == wfsCtor && idx + 1 < list.Count && list[idx + 1].opcode == OpCodes.Stfld)
                {
                    FieldInfo fi = list[idx + 1].operand as FieldInfo;
                    if (fi != null && fi.FieldType == typeof(object))
                    {
                        list[idx].opcode = OpCodes.Call;
                        list[idx].operand = waitSecondsMethod;
                    }
                }
            }
            return list;
        }

        static void InstallPathEnemyCollider(Harmony h, List<string> missing)
        {
            Type t = typeof(PlatformingLevelPathMovementEnemy);
            BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic;
            MethodInfo m = t.GetMethod("CalculateCollider", inst);
            pathEnemyCollider = t.GetProperty("collider", inst);
            pathEnemyRenderer = t.GetProperty("spriteRenderer", inst);
            if (m == null) { missing.Add("PlatformingLevelPathMovementEnemy.CalculateCollider"); return; }
            try
            {
                h.Patch(m, new HarmonyMethod(typeof(Determinism).GetMethod("PathEnemyColliderPrefix", BindingFlags.Static | BindingFlags.NonPublic)), null, null, null, null);
            }
            catch (Exception ex) { missing.Add("CalculateCollider (" + ex.Message + ")"); }
        }

        // Replaces SpriteRenderer.isVisible (which depends on monitor aspect ratio, overscan and window
        // visibility) with CupheadLevelCamera's logical 16:9 bounds so Run 'n Gun colliders match on both PCs.
        static bool PathEnemyColliderPrefix(PlatformingLevelPathMovementEnemy __instance)
        {
            if (!Lockstep.Active) return true;
            if (__instance == null || __instance.Dead) return false;
            Collider2D col = pathEnemyCollider != null ? (Collider2D)pathEnemyCollider.GetValue(__instance, null) : __instance.GetComponent<Collider2D>();
            SpriteRenderer sr = pathEnemyRenderer != null ? (SpriteRenderer)pathEnemyRenderer.GetValue(__instance, null) : __instance.GetComponent<SpriteRenderer>();
            if (col == null || sr == null || CupheadLevelCamera.Current == null) return false;
            if (!sr.enabled || !sr.gameObject.activeInHierarchy) { col.enabled = false; return false; }
            Bounds b = sr.bounds;
            col.enabled = CupheadLevelCamera.Current.ContainsPoint((Vector2)b.center, (Vector2)b.extents);
            return false;
        }

        static void Transpile(Harmony h, List<string> missing, MethodInfo m, string label)
        {
            if (m == null) { missing.Add(label); return; }
            try
            {
                h.Patch(m, null, null, new HarmonyMethod(typeof(Determinism).GetMethod("ClockTranspiler", BindingFlags.Static | BindingFlags.NonPublic)), null, null);
            }
            catch (Exception ex) { missing.Add(label + " (" + ex.Message + ")"); }
        }

        static IEnumerable<CodeInstruction> ClockTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo real = AccessTools.PropertyGetter(typeof(Time), "realtimeSinceStartup");
            MethodInfo clock = AccessTools.PropertyGetter(typeof(Lockstep), "Clock");
            foreach (CodeInstruction i in instructions)
            {
                if ((i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && i.operand as MethodInfo == real)
                {
                    i.opcode = OpCodes.Call;
                    i.operand = clock;
                }
                yield return i;
            }
        }

        static bool originalBackground, backgroundSaved;

        // Lobby and game must keep running when the window is not focused (two PCs, alt-tab, two test instances).
        public static void Background(bool on)
        {
            if (!backgroundSaved) { backgroundSaved = true; originalBackground = Application.runInBackground; }
            Application.runInBackground = on || originalBackground;
        }

        public static void Apply()
        {
            if (applied) return;
            applied = true;
            savedCapture = Time.captureFramerate; savedVSync = QualitySettings.vSyncCount; savedTarget = Application.targetFrameRate;
            savedFixed = Time.fixedDeltaTime; savedTimeScale = Time.timeScale;
            CoopPlugin.Log("Determinismo: fixedDeltaTime originale=" + savedFixed.ToString("R") + " vSync=" + savedVSync + " target=" + savedTarget);
            Time.captureFramerate = 60;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60;
            Time.fixedDeltaTime = 1f / 60f;
            Time.timeScale = 1f;
            Background(true);
        }

        public static void Restore()
        {
            ResetAudioWaits();
            if (!applied) return;
            applied = false;
            Time.captureFramerate = savedCapture;
            QualitySettings.vSyncCount = savedVSync;
            Application.targetFrameRate = savedTarget;
            Time.fixedDeltaTime = savedFixed;
            Time.timeScale = savedTimeScale <= 0f ? 1f : savedTimeScale;
        }

        // Free loading frames BEFORE the scene load starts: move the fixed-step phase (time - fixedTime)
        // away from the boundary so every lockstep frame runs exactly one FixedUpdate on both PCs.
        // The caller restores timeScale 1 at least one frame before any scene can activate.
        public static void AlignPhase()
        {
            if (!applied) return;
            float fd = Time.fixedDeltaTime;
            float phase = Time.time - Time.fixedTime;
            bool nearEdge = phase < fd * 0.25f || phase > fd * 0.75f;
            Time.timeScale = nearEdge ? 0.5f : 1f;
        }

        public static void EndFreeFrames()
        {
            if (applied) Time.timeScale = 1f;
        }

        // Keeps timing deterministic even if the options menu or game code overwrites vSync/targetFrameRate mid-session.
        public static void Enforce()
        {
            if (!applied) return;
            if (QualitySettings.vSyncCount != 0) QualitySettings.vSyncCount = 0;
            if (Time.captureFramerate != 60) Time.captureFramerate = 60;
            if (Application.targetFrameRate != 60) Application.targetFrameRate = 60;
            if (Mathf.Abs(Time.fixedDeltaTime - (1f / 60f)) > 1e-6f) Time.fixedDeltaTime = 1f / 60f;
        }
    }
}
