using App;
using App.Data;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using System;
using System.Collections;
using System.Reflection;

namespace YunYunLoader.Patches
{
    [HarmonyPatch(typeof(ScoreSelectScene), "CollectData")]
    internal class ScoreSelectScene_CollectData
    {
        private static void Postfix(ScoreSelectScene __instance, ref UniTask __result)
        {
            __result = CollectWithModdedSongs(__instance, __result);
        }

        private static async UniTask CollectWithModdedSongs(ScoreSelectScene instance, UniTask original)
        {
            await original;
            // pick up any songs added, changed, or removed since song select was last opened
            // use the games own loading indicator to prevent input and avoid undefined menu behavior while loading
            try
            {
                await Plugin.SyncCustomSongs().ConnectUI();
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                // the game only expects a cancellation out of CollectData, anything else would leave the desktop stuck in song mode
                // carry on with whatever is already loaded, songs that were mid-sync get picked up again on the next open
                Plugin.Log.LogError("Failed to sync custom songs, using the songs that are already loaded: " + e);
            }

            // reimplementation of ScoreSelectScene.CollectData
            // all members are private so we have to use reflection in order to recreate the functionality
            FieldInfo field = AccessTools.Field(typeof(ScoreSelectScene), "m_Data");
            // we have to work with generic dictionaries here as harmony fusses over specifics
            IDictionary dict = (IDictionary)field.GetValue(instance);

            // local ScoreData class is private
            Type scoreDataType = AccessTools.TypeByName("App.ScoreSelectScene+ScoreData");

            foreach (ModdedScoreData data in Plugin.ModdedSongs.Values)
            {
                object? newScoreData;

                if (data.ID is null)
                    continue;

                if (!dict.Contains(data.ID))
                {
                    newScoreData = Activator.CreateInstance(scoreDataType);
                    AccessTools.Field(scoreDataType, "MusicName").SetValue(newScoreData, data.ID);
                }
                else
                {
                    // if there is already a modded entry in the game's dictionary, just reuse it
                    newScoreData = dict[data.ID];
                }

                // mark the level as unlocked
                AccessTools.Field(scoreDataType, "Locked").SetValue(newScoreData, false);

                // build our fake ScoreInfo data
                FieldInfo infosField = AccessTools.Field(scoreDataType, "Infos");
                if (!(infosField.GetValue(newScoreData) is IDictionary infos))
                {
                    Plugin.Log.LogError("Failed to get Infos dictionary.");
                    continue;
                }
                foreach (ModdedLevelData d in data.Levels!)
                    infos[(ScoreLevel)d.Data!.Level] = new ScoreInfo { Id = d.ID, MusicName = data.ID, Level = d.Data!.Level, Timestamp = -1 };
                infosField.SetValue(newScoreData, infos);

                // build our fake ScoreLevelData data
                FieldInfo levelsField = AccessTools.Field(scoreDataType, "Levels");
                if (!(levelsField.GetValue(newScoreData) is IDictionary levels))
                {
                    Plugin.Log.LogError("Failed to get Levels dictionary.");
                    continue;
                }
                foreach (ModdedLevelData d in data.Levels!)
                    levels[(ScoreLevel)d.Data!.Level] = new ScoreLevelData { Level = (ScoreLevel)d.Data!.Level, Difficulty = d.Difficulty, MusicID = data.ID, Name = d.ID, TAG = "MOD", Group = ScoreGroup.Normal, Order = 0 };
                levelsField.SetValue(newScoreData, levels);

                // add the result
                dict[data.ID] = newScoreData;
            }
            // update the field with our modified dictionary
            field.SetValue(instance, dict);
        }
    }

    [HarmonyPatch(typeof(ScoreSelectScene), "CanPlay")]
    internal class ScoreSelectScene_CanPlay
    {
        private static bool Prefix(ScoreInfo info, ref bool __result)
        {
            if (Plugin.ModdedSongs.ContainsKey(info.Id))
            {
                __result = true;
                return false;
            }

            return true;
        }
    }
}
