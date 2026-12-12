using App.Audio;
using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace YunYunLoader.Patches
{
    [HarmonyPatch(typeof(SoundMediator), "Update")]
    internal class SoundMediator_Patches
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var clipMethod = AccessTools.PropertySetter(typeof(AudioSource), "clip");

            foreach (CodeInstruction instr in instructions)
            {
                if (instr.opcode == OpCodes.Callvirt && instr.operand is MethodInfo mi && mi == clipMethod) {
                    // push 'this' onto the stack
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    // call our set method instead of the original
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SoundMediator_Patches), nameof(SetClip)));
                }
                else
                    yield return instr;
            }
        }

        // modded songs play the full track and the source loops from 0, so jump back to the preview point after each wrap
        static void Postfix(AudioSource? ___m_SongSource, string? ___m_PlayCurrent)
        {
            if (___m_SongSource == null || ___m_SongSource.clip == null || !___m_SongSource.isPlaying || string.IsNullOrEmpty(___m_PlayCurrent))
                return;

            if (Plugin.ModdedSongs.TryGetValue(___m_PlayCurrent, out ModdedScoreData result)
                && result.PreviewTime > 0f
                && result.PreviewTime < ___m_SongSource.clip.length
                && ___m_SongSource.time < result.PreviewTime)
            {
                ___m_SongSource.time = result.PreviewTime;
            }
        }

        private static void SetClip(AudioSource source, AudioClip? clip, SoundMediator self)
        {
            if (!(AccessTools.Field(typeof(SoundMediator), "m_PlayCurrent").GetValue(self) is string current))
            {
                // if we can't get the current song, mirror original behavior
                source.clip = clip;
                if (clip != null)
                    source.time = 0f;
                return;
            }

            if (Plugin.ModdedSongs.TryGetValue(current, out ModdedScoreData result))
            {
                if (result.ID != null && Plugin.LoadedAudioClips.TryGetValue(result.ID, out AudioClip c))
                {
                    source.clip = c;
                    source.time = (result.PreviewTime > 0f && result.PreviewTime < c.length) ? result.PreviewTime : 0f;
                }
            }
            else
            {
                // if the song is not modded, use the original
                // the fade out also passes through here with a null clip, which can't be seeked
                source.clip = clip;
                if (clip != null)
                    source.time = 0f;
            }
        }
    }

    // prevent attempts to unload modded resources, ours are loaded via UnityWebRequest so they aren't a Resource
    // prevents an error in the logs
    // also destroys clips that were still previewing when they were unloaded
    [HarmonyPatch(typeof(Resources), nameof(Resources.UnloadAsset))]
    internal class Resources_UnloadAsset
    {
        private static bool Prefix(Object assetToUnload)
        {
            if (!(assetToUnload is AudioClip clip))
                return true;

            if (Plugin.ClipsPendingDestroy.Remove(clip))
            {
                Object.Destroy(clip);
                return false;
            }
            return !Plugin.LoadedAudioClips.ContainsValue(clip);
        }
    }
}
