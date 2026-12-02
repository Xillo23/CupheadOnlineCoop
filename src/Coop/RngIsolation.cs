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
        static readonly string[] CosmeticTypes = {
            "ChromaticAberrationFilmGrain",
            "AudioManagerComponent",
            "AudioManager",
            "ScrollingSpriteSpawner",
            "FlyingBlimpLevelScrollingSpriteSpawnerBase",
            "BaronessLevelForegroundChange",
            "RobotLevelScrollingSprite",
            "EffectLayerRotationRandomizer"
        };

        // Audio and visual coroutines on classes that also have gameplay logic.
        static readonly string[][] CosmeticCoroutines = {
            new string[] { "AbstractPlatformingLevelEnemy", "idle_audio_delayer_cr" },
            new string[] { "MausoleumLevelGhostBase", "idle_sound_cr" },
            new string[] { "DicePalaceMainLevelKingDice", "kd_laugh_cr" },
            new string[] { "ForestPlatformingLevelMushroomProjectile", "trail_cr" }
        };

        static UnityEngine.Random.State cosmetic;
        static bool initialized, inCosmetic;

        public static void Install(Harmony h, List<string> missing)
        {
            HarmonyMethod pre = new HarmonyMethod(typeof(RngIsolation).GetMethod("Pre", BindingFlags.Static | BindingFlags.NonPublic));
            HarmonyMethod fin = new HarmonyMethod(typeof(RngIsolation).GetMethod("Finalizer", BindingFlags.Static | BindingFlags.NonPublic));
            Assembly asm = typeof(PlayerData).Assembly;
            int patched = 0;

            foreach (string name in CosmeticTypes)
            {
                Type t = asm.GetType(name, false);
                if (t == null) { missing.Add("isolamento Random " + name); continue; }
                List<Type> types = new List<Type>();
                CollectTypes(t, types);
                foreach (Type type in types)
                    patched += PatchType(h, type, pre, fin, missing);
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
                        found += PatchType(h, type, pre, fin, missing);
                if (found == 0) missing.Add("isolamento Random " + pair[0] + "." + pair[1]);
                else patched += found;
            }

            Type[][] effectOverloads = {
                new Type[] { typeof(UnityEngine.Vector3) },
                new Type[] { typeof(UnityEngine.Vector3), typeof(UnityEngine.Vector3), typeof(bool) }
            };
            foreach (Type[] parameters in effectOverloads)
            {
                MethodInfo effect = AccessTools.DeclaredMethod(typeof(Effect), "Initialize", parameters);
                if (effect == null) missing.Add("isolamento Random Effect.Initialize (" + parameters.Length + " args)");
                else if (PatchMethod(h, effect, pre, fin, missing)) patched++;
            }
            CoopPlugin.Log("Isolamento Random: " + patched + " metodi cosmetici/audio isolati");
        }

        static void CollectTypes(Type t, List<Type> list)
        {
            list.Add(t);
            foreach (Type nested in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                CollectTypes(nested, list);
        }

        static int PatchType(Harmony h, Type type, HarmonyMethod pre, HarmonyMethod fin, List<string> missing)
        {
            int count = 0;
            if (type.ContainsGenericParameters) return 0;
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null || !UsesRandom(m)) continue;
                if (PatchMethod(h, m, pre, fin, missing)) count++;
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
                        dt == typeof(MinMax) || dt == typeof(ListExtensions)) return true;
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
    }
}
