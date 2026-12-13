using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace CupheadLanCoop
{
    // Cosmetic and audio-clock-driven code (film grain, audio variations, idle sound delays,
    // background scrolling sprites) that consumes UnityEngine.Random at times that can differ between
    // PCs runs on a separate Random stream, so the gameplay sequence stays identical.
    internal static class RngIsolation
    {
        // Whole cosmetic types (all nested types recursively included).
        // Subclasses of ScrollingSpriteSpawner and non-damaging Effect are discovered automatically below
        // so base game + DLC cosmetic spawners/FX stay isolated without per-level lists.
        static readonly string[] CosmeticTypes = {
            "ChromaticAberrationFilmGrain",
            "AudioManagerComponent",
            "AudioManager",
            "FlyingBlimpLevelScrollingSpriteSpawnerBase",
            "BaronessLevelForegroundChange",
            "EffectLayerRotationRandomizer",
            "FlyingMermaidLevelSeahorseSpray",
            "EffectRadius",
            "UITextAnimator",
            "UITMPAnimator",
            "TrainLevelForegroundDynamicizer",
            "TrainLevelPassenger",
            "MapAudioTimerZone"
        };

        // Purely cosmetic methods on classes that also have gameplay/timing logic.
        static readonly string[][] CosmeticMethods = {
            new string[] { "LevelBossDeathExploder", "GetRandomPoint" }
        };

        // Audio and visual coroutines on classes that also have gameplay logic.
        static readonly string[][] CosmeticCoroutines = {
            new string[] { "AbstractPlatformingLevelEnemy", "idle_audio_delayer_cr" },
            new string[] { "MausoleumLevelGhostBase", "idle_sound_cr" },
            new string[] { "DicePalaceMainLevelKingDice", "kd_laugh_cr" },
            new string[] { "ForestPlatformingLevelMushroomProjectile", "trail_cr" },
            new string[] { "RobotLevelRobotBodyPart", "death_effects_cr" },
            new string[] { "DicePalaceRabbitLevelRabbit", "idle_voice_sfx_cr" },
            new string[] { "DicePalaceMainLevelCard", "rising_hearts_cr" },
            new string[] { "TrainLevelPlatform", "spark_cr" },
            new string[] { "BeeLevelBackground", "middle_cr" },
            new string[] { "SallyStagePlayLevelBackgroundHandler", "flicker_cr" },
            new string[] { "AbstractLevelWeapon", "shot_cooldown_cr" }
        };

        // Camera shake coroutines use their own deterministic RNG stream (reseeded at every scene barrier)
        // so camera position / bounds stay identical on both PCs without ever touching gameplay RNG or audio RNG.
        static readonly string[] ShakeCoroutines = {
            "falloffShake_cr",
            "endlessShake_cr"
        };

        static UnityEngine.Random.State cosmetic, shake;
        static bool initialized, inCosmetic, shakeInitialized, inShake;
        static Type arrayExtType, enumUtilsType;

        public static void ResetShakeRng(int seed)
        {
            UnityEngine.Random.State saved = UnityEngine.Random.state;
            UnityEngine.Random.InitState(seed);
            shake = UnityEngine.Random.state;
            shakeInitialized = true;
            UnityEngine.Random.state = saved;
        }

        public static void Install(Harmony h, List<string> missing)
        {
            HarmonyMethod pre = new HarmonyMethod(typeof(RngIsolation).GetMethod("Pre", BindingFlags.Static | BindingFlags.NonPublic));
            HarmonyMethod fin = new HarmonyMethod(typeof(RngIsolation).GetMethod("Finalizer", BindingFlags.Static | BindingFlags.NonPublic));
            HarmonyMethod shakePre = new HarmonyMethod(typeof(RngIsolation).GetMethod("ShakePre", BindingFlags.Static | BindingFlags.NonPublic));
            HarmonyMethod shakeFin = new HarmonyMethod(typeof(RngIsolation).GetMethod("ShakeFinalizer", BindingFlags.Static | BindingFlags.NonPublic));
            Assembly asm = typeof(PlayerData).Assembly;
            arrayExtType = asm.GetType("ArrayExtensions", false);
            enumUtilsType = asm.GetType("EnumUtils", false);
            HashSet<MethodInfo> seen = new HashSet<MethodInfo>();
            int patched = 0;

            foreach (string name in CosmeticTypes)
            {
                Type t = asm.GetType(name, false);
                if (t == null) { missing.Add("isolamento Random " + name); continue; }
                List<Type> types = new List<Type>();
                CollectTypes(t, types);
                foreach (Type type in types)
                    patched += PatchType(h, type, pre, fin, missing, seen);
            }

            // Automatically isolate all ScrollingSpriteSpawner subclasses and pure cosmetic Effect subclasses
            // across the entire base game and DLC (excluding any Effect subclass with damage/parry logic).
            Type spawnerBase = typeof(ScrollingSpriteSpawner);
            Type effectBase = typeof(Effect);
            Type parryEffectBase = asm.GetType("AbstractParryEffect", false);
            foreach (Type t in asm.GetTypes())
            {
                if (t.IsNested || t.IsAbstract || t.ContainsGenericParameters) continue;
                bool isSpawner = spawnerBase.IsAssignableFrom(t);
                bool isCosmeticEffect = t != effectBase && effectBase.IsAssignableFrom(t) &&
                    (parryEffectBase == null || !parryEffectBase.IsAssignableFrom(t)) && !HasDamageField(t);
                if (!isSpawner && !isCosmeticEffect) continue;
                List<Type> types = new List<Type>();
                CollectTypes(t, types);
                foreach (Type type in types)
                    patched += PatchType(h, type, pre, fin, missing, seen);
            }

            foreach (string[] pair in CosmeticMethods)
            {
                Type t = asm.GetType(pair[0], false);
                MethodInfo m = t == null ? null : AccessTools.DeclaredMethod(t, pair[1]);
                if (m == null) missing.Add("isolamento Random " + pair[0] + "." + pair[1]);
                else if (seen.Add(m) && PatchMethod(h, m, pre, fin, missing)) patched++;
            }

            foreach (string[] pair in CosmeticCoroutines)
            {
                Type t = asm.GetType(pair[0], false);
                if (t == null) { missing.Add("isolamento Random " + pair[0] + "." + pair[1]); continue; }
                List<Type> types = new List<Type>();
                CollectTypes(t, types);
                int found = 0;
                foreach (Type type in types)
                    if (type.Name.IndexOf(pair[1], StringComparison.Ordinal) >= 0)
                        found += PatchType(h, type, pre, fin, missing, seen);
                if (found == 0) missing.Add("isolamento Random " + pair[0] + "." + pair[1]);
                else patched += found;
            }

            MethodInfo effectCreate = AccessTools.DeclaredMethod(typeof(Effect), "Create", new Type[] { typeof(UnityEngine.Vector3), typeof(UnityEngine.Vector3) });
            if (effectCreate == null) missing.Add("isolamento Random Effect.Create(Vector3, Vector3)");
            else if (seen.Add(effectCreate) && PatchMethod(h, effectCreate, pre, fin, missing)) patched++;

            Type[][] effectOverloads = {
                new Type[] { typeof(UnityEngine.Vector3) },
                new Type[] { typeof(UnityEngine.Vector3), typeof(UnityEngine.Vector3), typeof(bool) }
            };
            foreach (Type[] parameters in effectOverloads)
            {
                MethodInfo effect = AccessTools.DeclaredMethod(typeof(Effect), "Initialize", parameters);
                if (effect == null) missing.Add("isolamento Random Effect.Initialize (" + parameters.Length + " args)");
                else if (seen.Add(effect) && PatchMethod(h, effect, pre, fin, missing)) patched++;
            }

            int shakePatched = 0;
            List<Type> camTypes = new List<Type>();
            CollectTypes(typeof(AbstractCupheadGameCamera), camTypes);
            foreach (string cname in ShakeCoroutines)
            {
                int found = 0;
                foreach (Type type in camTypes)
                    if (type.Name.IndexOf(cname, StringComparison.Ordinal) >= 0)
                        found += PatchType(h, type, shakePre, shakeFin, missing, seen);
                if (found == 0) missing.Add("isolamento Shake AbstractCupheadGameCamera." + cname);
                else shakePatched += found;
            }
            CoopPlugin.Log("Isolamento Random: " + patched + " metodi cosmetici/audio + " + shakePatched + " shake isolati");
        }

        static bool HasDamageField(Type t)
        {
            for (Type cur = t; cur != null && cur != typeof(Effect); cur = cur.BaseType)
            {
                foreach (FieldInfo f in cur.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (f.FieldType == typeof(DamageDealer) || f.FieldType == typeof(DamageReceiver)) return true;
            }
            return false;
        }

        static void CollectTypes(Type t, List<Type> list)
        {
            list.Add(t);
            foreach (Type nested in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                CollectTypes(nested, list);
        }

        static int PatchType(Harmony h, Type type, HarmonyMethod pre, HarmonyMethod fin, List<string> missing, HashSet<MethodInfo> seen)
        {
            int count = 0;
            if (type.ContainsGenericParameters) return 0;
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null || !UsesRandom(m)) continue;
                if (seen.Add(m) && PatchMethod(h, m, pre, fin, missing)) count++;
            }
            return count;
        }

        static bool PatchMethod(Harmony h, MethodInfo method, HarmonyMethod pre, HarmonyMethod fin, List<string> missing)
        {
            try { h.Patch(method, pre, null, null, fin, null); return true; }
            catch (Exception ex)
            {
                missing.Add("isolamento " + method.DeclaringType.Name + "." + method.Name + ": " + ex.Message);
                return false;
            }
        }

        static bool UsesRandom(MethodInfo m)
        {
            byte[] il = m.GetMethodBody().GetILAsByteArray();
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x28 && il[i] != 0x6F) continue;
                try
                {
                    MethodBase target = m.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1));
                    if (target == null) continue;
                    Type dt = target.DeclaringType;
                    if (dt == typeof(UnityEngine.Random) || dt == typeof(MathUtils) || dt == typeof(Rand) ||
                        dt == typeof(MinMax) || dt == typeof(ListExtensions) ||
                        (arrayExtType != null && dt == arrayExtType) ||
                        (enumUtilsType != null && dt == enumUtilsType)) return true;
                }
                catch { }
            }
            return false;
        }

        static void Pre(out UnityEngine.Random.State? __state)
        {
            __state = null;
            if (!Lockstep.Active || inCosmetic) return;
            __state = UnityEngine.Random.state;
            if (!initialized) { initialized = true; UnityEngine.Random.InitState(0x5EED); cosmetic = UnityEngine.Random.state; }
            UnityEngine.Random.state = cosmetic;
            inCosmetic = true;
        }

        static Exception Finalizer(Exception __exception, UnityEngine.Random.State? __state)
        {
            if (__state.HasValue)
            {
                cosmetic = UnityEngine.Random.state;
                UnityEngine.Random.state = __state.Value;
                inCosmetic = false;
            }
            return __exception;
        }

        static void ShakePre(out UnityEngine.Random.State? __state)
        {
            __state = null;
            if (!Lockstep.Active || inCosmetic || inShake) return;
            __state = UnityEngine.Random.state;
            if (!shakeInitialized) { shakeInitialized = true; UnityEngine.Random.InitState(0x54A4E); shake = UnityEngine.Random.state; }
            UnityEngine.Random.state = shake;
            inShake = true;
        }

        static Exception ShakeFinalizer(Exception __exception, UnityEngine.Random.State? __state)
        {
            if (__state.HasValue)
            {
                shake = UnityEngine.Random.state;
                UnityEngine.Random.state = __state.Value;
                inShake = false;
            }
            return __exception;
        }
    }
}
