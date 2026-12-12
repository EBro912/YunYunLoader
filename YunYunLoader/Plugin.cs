using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using App;
using Cysharp.Threading.Tasks;
using ILib.ServInject;
using UnityEngine;
using UnityEngine.Localization.Settings;
using UnityEngine.Localization.Tables;
using UnityEngine.Networking;
using YYNoteEditor;
using Newtonsoft.Json;

namespace YunYunLoader
{
    [BepInPlugin("YunYunLoader", "YunYunLoader", "1.5.0")]
    public class Plugin : BaseUnityPlugin
    {
        private readonly Harmony Harmony = new Harmony("YunYunLoader");

        internal static ManualLogSource Log;
        
        internal static readonly Dictionary<string, AudioClip> LoadedAudioClips = new Dictionary<string, AudioClip>();
        internal static readonly HashSet<AudioClip> ClipsPendingDestroy = new HashSet<AudioClip>();
        internal static readonly Dictionary<string, Sprite> LoadedSprites = new Dictionary<string, Sprite>();
        internal static readonly Dictionary<string, ModdedScoreData> ModdedSongs = new Dictionary<string, ModdedScoreData>();
        private sealed class LoadedSource
        {
            public string Fingerprint = "";
            // null when the source failed to load, so we don't retry it until it changes on disk
            public string? SongId;
        }

        private static readonly Dictionary<string, LoadedSource> LoadedSources = new Dictionary<string, LoadedSource>(StringComparer.OrdinalIgnoreCase);
        private static bool IsLoadingSongs;

        // true if every song loaded successfully in the last full load
        private static bool LastLoadClean;

        internal static bool IsModdedSongResult;
        internal static bool SavedIsPlayedPost;
        internal static bool SavedIsRankingEntry;

        private static readonly string SongsPath = Paths.GameRootPath + "\\Songs";
        private static readonly string ExtractedZipsPath = Path.Combine(Path.GetTempPath(), "YunYunLoader");

        private void Awake()
        {
            Log = Logger;

            Harmony.PatchAll();

            if (!Directory.Exists(SongsPath))
            {
                Directory.CreateDirectory(SongsPath);
                Logger.LogWarning("Created Songs directory at " + SongsPath);
            }

            Logger.LogInfo("YunYunLoader loaded!");
        }

        async UniTaskVoid Start()
        {
            await LoadCustomSongs();

            LocalizedStringDatabase db = LocalizationSettings.StringDatabase;
            PopulateScoreDataTable(db.GetTable("ScoreData"));
            // hook our table postprocessor into the localization system, the base game doesn't use it
            db.TablePostprocessor = new ScoreDataTablePostprocessor(db.TablePostprocessor);
        }

        // changes whenever anything at any depth inside a song folder is added, removed, renamed, or edited, or a zip is rewritten
        private static string GetFingerprint(string path)
        {
            if (Directory.Exists(path))
            {
                long maxWriteTicks = Directory.GetLastWriteTimeUtc(path).Ticks;
                long totalBytes = 0;
                int entryCount = 0;
                // folders are included since renaming a file only updates its parent folder's write time
                foreach (FileSystemInfo entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                {
                    try
                    {
                        entryCount++;
                        if (entry is FileInfo fileInfo)
                            totalBytes += fileInfo.Length;
                        if (entry.LastWriteTimeUtc.Ticks > maxWriteTicks)
                            maxWriteTicks = entry.LastWriteTimeUtc.Ticks;
                    }
                    catch
                    {
                        // ignore transient files disappearing mid-scan
                    }
                }
                return $"{entryCount}:{maxWriteTicks}:{totalBytes}";
            }
            var info = new FileInfo(path);
            return info.LastWriteTimeUtc.Ticks + ":" + info.Length;
        }

        private static void DestroyAudioClipIfUnused(AudioClip clip)
        {
            foreach (AudioSource source in UnityEngine.Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None))
            {
                if (source.clip == clip)
                {
                    ClipsPendingDestroy.Add(clip);
                    return;
                }
            }
            UnityEngine.Object.Destroy(clip);
        }

        internal static async UniTask<bool> LoadCustomSongs()
        {
            // avoid rerunning a manual load a second time if a load is already running and reuse the result
            if (IsLoadingSongs)
            {
                while (IsLoadingSongs)
                    await UniTask.Yield();
                return LastLoadClean;
            }

            IsLoadingSongs = true;
            // stays false if this load throws partway through
            LastLoadClean = false;
            try
            {
                foreach (AudioClip oldClip in LoadedAudioClips.Values)
                    DestroyAudioClipIfUnused(oldClip);

                ModdedSongs.Clear();
                LoadedAudioClips.Clear();
                LoadedSprites.Clear();
                LoadedSources.Clear();

                if (Directory.Exists(ExtractedZipsPath))
                    Directory.Delete(ExtractedZipsPath, true);
                Directory.CreateDirectory(ExtractedZipsPath);

                int songsAvailable = 0;
                int songsLoaded = 0;

                foreach (string dir in Directory.GetDirectories(SongsPath))
                {
                    songsAvailable++;
                    string? songId = await LoadSongFromDirectory(dir);
                    LoadedSources[dir] = new LoadedSource { Fingerprint = GetFingerprint(dir), SongId = songId };
                    if (songId != null)
                        songsLoaded++;
                }

                foreach (string zipPath in Directory.GetFiles(SongsPath, "*.zip"))
                {
                    songsAvailable++;
                    string? songId = await LoadSongFromZip(zipPath);
                    LoadedSources[zipPath] = new LoadedSource { Fingerprint = GetFingerprint(zipPath), SongId = songId };
                    if (songId != null)
                        songsLoaded++;
                }

                PopulateScoreDataTable(LocalizationSettings.StringDatabase.GetTable("ScoreData"));

                Log.LogInfo($"Loaded {LoadedAudioClips.Count} audio clips.");
                Log.LogInfo($"Loaded {LoadedSprites.Count} custom sprites.");
                Log.LogInfo($"Loaded {songsLoaded}/{songsAvailable} custom songs!");

                // return true if everything loaded cleanly
                LastLoadClean = songsLoaded == songsAvailable;
                return LastLoadClean;
            }
            finally
            {
                IsLoadingSongs = false;
            }
        }

        // incrementally load new/changed songs and unload removed ones, run whenever song select is opened
        internal static async UniTask SyncCustomSongs()
        {
            if (!Directory.Exists(SongsPath))
                return;

            // wait for a running load (e.g. the startup load) so song select doesn't get a partial song list
            while (IsLoadingSongs)
                await UniTask.Yield();

            IsLoadingSongs = true;
            try
            {
                // a preview replaced by another song drops its clip without calling UnloadAsset, so clean up leftovers here too
                foreach (AudioClip pendingClip in ClipsPendingDestroy.ToList())
                {
                    ClipsPendingDestroy.Remove(pendingClip);
                    DestroyAudioClipIfUnused(pendingClip);
                }

                string[] currentSources = Directory.GetDirectories(SongsPath)
                    .Concat(Directory.GetFiles(SongsPath, "*.zip"))
                    .ToArray();
                var currentSet = new HashSet<string>(currentSources, StringComparer.OrdinalIgnoreCase);

                bool freedSongId = false;

                int removedCount = 0;
                foreach (string sourcePath in LoadedSources.Keys.Where(p => !currentSet.Contains(p)).ToList())
                {
                    if (LoadedSources[sourcePath].SongId != null)
                        freedSongId = true;
                    UnloadSource(sourcePath);
                    removedCount++;
                }

                var sourcesToLoad = new List<(string Path, string Fingerprint)>();
                foreach (string sourcePath in currentSources)
                {
                    string fingerprint = GetFingerprint(sourcePath);
                    if (LoadedSources.TryGetValue(sourcePath, out LoadedSource? existing))
                    {
                        if (existing.Fingerprint == fingerprint)
                            continue;
                        if (existing.SongId != null)
                            freedSongId = true;
                        UnloadSource(sourcePath);
                    }
                    sourcesToLoad.Add((sourcePath, fingerprint));
                }

                //retry failed songs in case one of them is no longer a duplicate and can be loaded cleanly
                if (freedSongId)
                {
                    foreach (KeyValuePair<string, LoadedSource> failed in LoadedSources.Where(entry => entry.Value.SongId == null).ToList())
                        sourcesToLoad.Add((failed.Key, failed.Value.Fingerprint));
                }

                int addedCount = 0;
                foreach ((string sourcePath, string fingerprint) in sourcesToLoad)
                {
                    string? songId = Directory.Exists(sourcePath)
                        ? await LoadSongFromDirectory(sourcePath)
                        : await LoadSongFromZip(sourcePath);
                    LoadedSources[sourcePath] = new LoadedSource { Fingerprint = fingerprint, SongId = songId };
                    if (songId != null)
                        addedCount++;
                }

                if (addedCount > 0)
                {
                    PopulateScoreDataTable(LocalizationSettings.StringDatabase.GetTable("ScoreData"));
                    Log.LogInfo($"Loaded {addedCount} new custom song(s).");
                }
                if (removedCount > 0)
                    Log.LogInfo($"Unloaded {removedCount} removed custom song(s).");
            }
            finally
            {
                IsLoadingSongs = false;
            }
        }

        private static void UnloadSource(string sourcePath)
        {
            if (LoadedSources.TryGetValue(sourcePath, out LoadedSource? source) && source.SongId != null)
            {
                ModdedSongs.Remove(source.SongId);
                if (LoadedAudioClips.TryGetValue(source.SongId, out AudioClip? oldClip))
                {
                    LoadedAudioClips.Remove(source.SongId);
                    DestroyAudioClipIfUnused(oldClip);
                }
                LoadedSprites.Remove(source.SongId);
            }
            LoadedSources.Remove(sourcePath);
        }

        private static async UniTask<string?> LoadSongFromZip(string zipPath)
        {
            string extractDir = Path.Combine(ExtractedZipsPath, Path.GetFileNameWithoutExtension(zipPath));
            // extract off the main thread so large zips don't hitch the game
            bool extracted = await UniTask.RunOnThreadPool(() =>
            {
                try
                {
                    Directory.CreateDirectory(ExtractedZipsPath);
                    if (Directory.Exists(extractDir))
                        Directory.Delete(extractDir, true);
                    ZipFile.ExtractToDirectory(zipPath, extractDir);
                    return true;
                }
                catch
                {
                    return false;
                }
            });
            if (!extracted)
            {
                Log.LogError("Failed to extract zip " + zipPath);
                return null;
            }
            return await LoadSongFromDirectory(ResolveSongDirectory(extractDir));
        }

        // support both flat and nested zips (like the ones exported from YunYunEditor)
        private static string ResolveSongDirectory(string extractDir)
        {
            if (File.Exists(Path.Combine(extractDir, "song.json")))
                return extractDir;

            string[] subDirs = Directory.GetDirectories(extractDir);
            if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "song.json")))
                return subDirs[0];

            return extractDir;
        }

        private static async UniTask<string?> LoadSongFromDirectory(string dir)
        {
            if (!File.Exists(dir + "\\song.json"))
            {
                Log.LogWarning("No song.json found in " + dir + ", skipping!");
                return null;
            }
            ModdedScoreData? data;
            try
            {
                string json = await File.ReadAllTextAsync(dir + "\\song.json");
                data = JsonConvert.DeserializeObject<ModdedScoreData>(json);
            }
            catch
            {
                Log.LogError("Failed to parse song.json in " + dir);
                return null;
            }

            if (data is null)
            {
                Log.LogError("Failed to parse song.json in " + dir);
                return null;
            }

            bool failure = false;
            foreach (FieldInfo f in typeof(ModdedScoreData).GetFields())
            {
                if (f.GetValue(data) is null)
                {
                    Log.LogError("Missing field " + f.Name + " in song.json in " + dir);
                    failure = true;
                }
            }
            if (failure || data.ID is null)
                return null;

            if (ModdedSongs.ContainsKey(data.ID))
            {
                Log.LogWarning("Duplicate song ID " + data.ID + " in " + dir + ", skipping!");
                return null;
            }

            // a custom song that reuses a base game ID would replace that song's charts and text,
            // and the base song's results would count as modded, which blocks its story flags
            if (IsBaseGameSong(data.ID))
            {
                Log.LogError("Song ID " + data.ID + " in " + dir + " is already used by a base game song, skipping! Change the ID in song.json.");
                return null;
            }

            // load the charts before the audio so a song with nothing playable fails before anything is registered
            foreach (ModdedLevelData l in data.Levels!)
            {
                ScoreData? score;
                try
                {
                    string json = await File.ReadAllTextAsync(dir + "\\" + l.Path);
                    score = JsonConvert.DeserializeObject<ScoreData>(json);
                }
                catch
                {
                    Log.LogError("Failed to parse song data " + l.Path + " in " + dir);
                    continue;
                }

                if (score == null)
                {
                    Log.LogError("Failed to parse song data " + l.Path + " in " + dir);
                    continue;
                }

                // the level ID keys the editor credit text and the leaderboard lookup, so it has to be unique across every song
                // the chart's file name isn't (most songs have a level1.json), so build it from the song ID like the base game does
                string levelId = data.ID + "_LV" + score.Level;
                if (IsBaseGameScore(levelId))
                {
                    Log.LogError("Level ID " + levelId + " for " + l.Path + " in " + dir + " is already used by a base game chart, skipping! Change the song ID in song.json.");
                    continue;
                }

                l.ID = levelId;
                l.Data = score;
            }

            // a level without chart data would throw when song select or the game reads it, so drop it and keep the rest
            data.Levels.RemoveAll(l => l.Data is null);
            if (data.Levels.Count == 0)
            {
                Log.LogError("No playable levels in " + dir + ", skipping!");
                return null;
            }

            AudioClip? clip = await LoadOggAsync(dir + "\\" + data.Audio);
            if (clip is null)
                return null;

            if (!string.IsNullOrEmpty(data.Icon))
            {
                Texture2D? texture = await LoadTextureAsync(dir + "\\" + data.Icon);
                if (texture is null)
                {
                    Log.LogWarning("Failed to load icon " + data.Icon + " from song.json in " + dir + ", skipping!");
                }
                else
                {
                    Sprite sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f));
                    if (!LoadedSprites.TryAdd(data.ID, sprite))
                    {
                        Log.LogWarning(data.ID + " already has a loaded sprite, skipping!");
                    }
                }
            }

            if (!LoadedAudioClips.TryAdd(data.ID, clip))
            {
                Log.LogWarning(data.ID + " already has a loaded audio, skipping!");
            }
            ModdedSongs[data.ID] = data;
            return data.ID;
        }

        // song and chart IDs used by the base game, read once from the game's master data
        // this also covers the songs that are in the data but not in the song list (yet)
        private static HashSet<string>? BaseGameSongIds;
        private static HashSet<string>? BaseGameScoreIds;

        private static void LoadBaseGameIds()
        {
            if (BaseGameSongIds != null && BaseGameScoreIds != null)
                return;

            BaseGameSongIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            BaseGameScoreIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // read it the same way DataStorage.Init does, the game's own copy may not be bound yet when we first load
                string json = Resources.Load<TextAsset>("YunYun/data").text;
                foreach (App.Data.ScoreLevelData level in JsonUtility.FromJson<MasterData>(json).Data.ScoreLevelData)
                {
                    if (!string.IsNullOrEmpty(level.MusicID))
                        BaseGameSongIds.Add(level.MusicID);
                    if (!string.IsNullOrEmpty(level.Name))
                        BaseGameScoreIds.Add(level.Name);
                }
            }
            catch (Exception e)
            {
                // don't block every custom song over this, the checks just can't run
                Log.LogWarning("Failed to read the base game song data, custom song IDs can't be checked against it: " + e.Message);
            }
        }

        private static bool IsBaseGameSong(string id)
        {
            LoadBaseGameIds();
            return BaseGameSongIds!.Contains(id);
        }

        private static bool IsBaseGameScore(string id)
        {
            LoadBaseGameIds();
            return BaseGameScoreIds!.Contains(id);
        }

        internal static void PopulateScoreDataTable(StringTable? table)
        {
            if (table == null)
                return;

            // modded songs only have one language (for now), so just use whatever it is every time regardless of locale
            foreach (ModdedScoreData data in ModdedSongs.Values)
            {
                table.AddEntry(data.ID, data.Title);
                table.AddEntry(data.ID + "_ARTIST", data.Artist);
                table.AddEntry(data.ID + "_LISTARTIST", data.ListArtist);
                table.AddEntry(data.ID + "_LYRICS", data.Lyricist);
                table.AddEntry(data.ID + "_COMP", data.Composer);
                table.AddEntry(data.ID + "_ARRAN", data.Arranger);

                if (data.Levels == null)
                    continue;

                foreach (ModdedLevelData l in data.Levels)
                {
                    if (!string.IsNullOrEmpty(l.ID))
                        table.AddEntry(l.ID + "_EDITOR", l.Editor);
                }
            }
        }

        private static async UniTask<AudioClip?> LoadOggAsync(string path)
        {
            // Uri.AbsoluteUri escapes spaces, #, %, and Unicode; UnityWebRequest also treats unescaped '+' as a space
            string uri = new Uri(Path.GetFullPath(path)).AbsoluteUri.Replace("+", "%2B");
            using UnityWebRequest www = UnityWebRequestMultimedia.GetAudioClip(uri, AudioType.OGGVORBIS);
            var operation = www.SendWebRequest();
            while (!operation.isDone)
                await UniTask.Yield();

            if (www.result != UnityWebRequest.Result.Success)
            {
                Log.LogError("Failed to load .ogg file from " + path);
                return null;
            }
            
            return DownloadHandlerAudioClip.GetContent(www);
        }
        
        private static async UniTask<Texture2D?> LoadTextureAsync(string path)
        {
            string uri = new Uri(Path.GetFullPath(path)).AbsoluteUri.Replace("+", "%2B");
            using UnityWebRequest www = UnityWebRequestTexture.GetTexture(uri);
            var operation = www.SendWebRequest();
            while (!operation.isDone)
                await UniTask.Yield();

            if (www.result != UnityWebRequest.Result.Success)
            {
                Log.LogError("Failed to load .png/.jpg file from " + path);
                return null;
            }
            
            return DownloadHandlerTexture.GetContent(www);
        }

        public static async UniTask Notify(string text)
        {
            await ServInjector.Resolve<ISystemUI>().Notify(text);
        }
        
        public static async UniTask<bool> Confirm(string text)
        {
            return await ServInjector.Resolve<ISystemUI>().Confirm(text);
        }
        
        internal static bool IsModdedSong(string? musicId)
        {
            return musicId != null && ModdedSongs.ContainsKey(musicId);
        }
        
        internal static bool IsModdedScoreId(string scoreId)
        {
            if (string.IsNullOrEmpty(scoreId))
                return false;
            foreach (ModdedScoreData data in ModdedSongs.Values)
            {
                if (data.Levels is null)
                    continue;
                foreach (ModdedLevelData level in data.Levels)
                {
                    if (level.ID == scoreId)
                        return true;
                }
            }
            return false;
        }
    }
}