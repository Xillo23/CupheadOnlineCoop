using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CupheadLanCoop
{
    // Scene loads in session: our own loading sequence replaces SceneLoader.loop_cr and drives the
    // game's original coroutines (in_cr, load_cr, icon fades, out_cr) via reflection, so that:
    //  - in_cr runs in lockstep (same frames on both PCs);
    //  - PlayerData hash barrier, then free loading frames (neutral input, no network wait);
    //  - blocking barrier inside sceneLoaded (after Awake, before any Start/Update), lockstep restarts at frame 0;
    //  - every remaining wait is decided by the "stage" carried inside the input packets.
    internal static class SceneSync
    {
        static FieldInfo currentlyLoading, doneLoading;
        static MethodInfo inCr, loadCr, iconInCr, iconOutCr, outCr;

        public static void Install(Harmony h, List<string> missing)
        {
            Type t = typeof(SceneLoader);
            BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic;
            currentlyLoading = t.GetField("currentlyLoading", BindingFlags.Static | BindingFlags.NonPublic);
            doneLoading = t.GetField("doneLoadingSceneAsync", inst);
            inCr = t.GetMethod("in_cr", inst); loadCr = t.GetMethod("load_cr", inst);
            iconInCr = t.GetMethod("iconFadeIn_cr", inst); iconOutCr = t.GetMethod("iconFadeOut_cr", inst);
            outCr = t.GetMethod("out_cr", inst);
            MethodInfo load = t.GetMethod("load", inst);
            if (currentlyLoading == null || doneLoading == null || inCr == null || loadCr == null || iconInCr == null ||
                iconOutCr == null || outCr == null || load == null)
            {
                missing.Add("SceneLoader (contratto loop_cr cambiato: sessione impossibile)");
                return;
            }
            h.Patch(load, new HarmonyMethod(typeof(SceneSync).GetMethod("LoadPrefix", BindingFlags.Static | BindingFlags.NonPublic)), null, null, null, null);
            MethodInfo awake = typeof(AbstractMonoBehaviour).GetMethod("Awake", inst);
            if (awake == null) missing.Add("AbstractMonoBehaviour.Awake (reseed pre-Awake)");
            else h.Patch(awake, new HarmonyMethod(typeof(SceneSync).GetMethod("AwakePrefix", BindingFlags.Static | BindingFlags.NonPublic)), null, null, null, null);
            MethodInfo levelStart = typeof(Level).GetMethod("Start", inst);
            if (levelStart == null) missing.Add("Level.Start (EndTransitionDelay)");
            else h.Patch(levelStart, new HarmonyMethod(typeof(SceneSync).GetMethod("LevelStartPrefix", BindingFlags.Static | BindingFlags.NonPublic)), null, null, null, null);
            MethodInfo imageFadeMove = null;
            foreach (Type nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                if (nt.Name.IndexOf("imageFade_cr", StringComparison.Ordinal) >= 0)
                {
                    imageFadeMove = nt.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    if (imageFadeMove != null) break;
                }
            if (imageFadeMove == null) missing.Add("SceneLoader.imageFade_cr (EndTransitionDelay)");
            else h.Patch(imageFadeMove, null, new HarmonyMethod(typeof(SceneSync).GetMethod("ImageFadePostfix", BindingFlags.Static | BindingFlags.NonPublic)), null, null, null);
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        static bool LoadPrefix(SceneLoader __instance)
        {
            if (!Lockstep.Active) return true;
            string scene = SceneLoader.SceneName;
            if (scene != "scene_slot_select" && scene != "scene_cutscene_dlc_saltbaker_prebattle")
                AudioManager.HandleSnapshot(AudioManager.Snapshots.Loadscreen.ToString(), 5f);
            __instance.StartCoroutine(SessionLoop(__instance));
            return false;
        }

        static IEnumerator Call(SceneLoader l, MethodInfo m) { return (IEnumerator)m.Invoke(l, null); }

        static IEnumerator SessionLoop(SceneLoader l)
        {
            currentlyLoading.SetValue(null, true);
            yield return l.StartCoroutine(Call(l, inCr));
            string scene = SceneLoader.SceneName;
            if (scene == "scene_title" || scene == "scene_slot_select")
                Session.End(""); // back to the title on both PCs at the same lockstep frame: natural end
            else if (Lockstep.Active)
            {
                // Capture prevScene BEFORE LoadingEntryBarrier increments loadSeq and enters free frames,
                // so objects spawned by the outgoing scene during AlignPhase never burn ReseededFor.
                prevScene = SceneManager.GetActiveScene();
                hasPrevScene = true;
                Session.LoadingEntryBarrier();
                Lockstep.EnterLoading();
                for (int i = 0; i < 3; i++) { Determinism.AlignPhase(); yield return null; }
                Determinism.EndFreeFrames();
                yield return null; // timeScale is 1 again before the scene can activate
            }
            bool iconDone = false;
            l.StartCoroutine(Call(l, loadCr));
            l.StartCoroutine(Then(Call(l, iconInCr), delegate { iconDone = true; }));
            yield return l.StartCoroutine(Gate(1, delegate { return iconDone && (bool)doneLoading.GetValue(l); }));
            if (SceneLoader.SceneName != "scene_slot_select") AudioManager.SnapshotReset(SceneLoader.SceneName, 0.15f);
            AsyncOperation op = Resources.UnloadUnusedAssets();
            yield return l.StartCoroutine(Gate(2, delegate { return op.isDone; }));
            yield return l.StartCoroutine(Call(l, iconOutCr));
            yield return l.StartCoroutine(Call(l, outCr));
            SceneLoader.properties.Reset();
            currentlyLoading.SetValue(null, false);
            CoopPlugin.Log("Caricamento completato: " + SceneLoader.SceneName + " epoch=" + Lockstep.Epoch + " frame=" + Lockstep.Frame);
        }

        static IEnumerator Then(IEnumerator inner, Action done)
        {
            while (inner.MoveNext()) yield return inner.Current;
            done();
        }

        // Proceeds on the first lockstep frame where BOTH PCs reported the local condition.
        static IEnumerator Gate(byte stage, Func<bool> ready)
        {
            while (true)
            {
                bool ok = ready();
                if (!Lockstep.Active)
                {
                    if (ok) yield break;
                }
                else
                {
                    if (ok && Lockstep.LocalStage < stage) Lockstep.LocalStage = stage;
                    if (Lockstep.AgreedStage() >= stage) yield break;
                }
                yield return null;
            }
        }

        public static int ReseededFor = -1;
        static Scene prevScene;
        static bool hasPrevScene;

        public static void Reset() { hasPrevScene = false; Determinism.ResetAudioWaits(); }

        // Keep Level.start*_cr intro delay independent of disk load speed (iconFadeIn_cr mutates EndTransitionDelay,
        // and startPlatforming_cr reads it after WaitForEndOfFrame).
        static void LevelStartPrefix()
        {
            if (Lockstep.Active) SceneLoader.EndTransitionDelay = 0.6f;
        }

        static void ImageFadePostfix()
        {
            if (Lockstep.Active) SceneLoader.EndTransitionDelay = 0.6f;
        }

        // Scene activation runs Awake BEFORE our sceneLoaded barrier: the first Awake of an object of
        // the target scene reseeds Random, so every Awake of the activation sees the same sequence.
        // On same-scene reloads (retry/resync), SceneLoader skips scene_load_helper while the old scene
        // is still alive for a few frames: ignore objects belonging to prevScene so ReseededFor is never
        // burned before the new scene activates.
        static void AwakePrefix(AbstractMonoBehaviour __instance)
        {
            if (!Lockstep.Active || Lockstep.Running || ReseededFor == Session.LoadSeq) return;
            Scene s = __instance.gameObject.scene;
            if (hasPrevScene && s == prevScene) return;
            if (s.name != SceneLoader.SceneName) return;
            ReseededFor = Session.LoadSeq;
            UnityEngine.Random.InitState(Session.SeedFor(Session.LoadSeq, 1));
            CoopPlugin.Log("Reseed pre-Awake da " + __instance.GetType().Name + " seq=" + Session.LoadSeq);
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                CoopPlugin.Log("sceneLoaded " + scene.name + " active=" + Lockstep.Active + " running=" + Lockstep.Running);
                if (scene.name == "scene_load_helper") hasPrevScene = false;
                if (!Lockstep.Active || Lockstep.Running || scene.name != SceneLoader.SceneName) return;
                hasPrevScene = false;
                Determinism.ResetAudioWaits();
                Session.ActivationBarrier(scene.name);
            }
            catch (Exception ex)
            {
                CoopPlugin.Log("Barriera fallita: " + ex);
                Session.End(L.Join(L.M("internal"), "loading barrier"));
            }
        }
    }
}
