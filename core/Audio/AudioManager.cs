/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Numerics;
using System.Runtime.InteropServices;
using LunarRay.Assets;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Audio;

public enum AudioBus
{
    Master = 0,
    Sfx = 1,
    Music = 2,
    Ambient = 3,
    Ui = 4,
}

/// <summary>
/// VFS-backed 2D/3D audio manager built on Raylib's miniaudio backend.
/// Supports mix buses (master, sfx, music, ambient, ui), pooled overlapping SFX aliases,
/// 3D positional distance attenuation & stereo pan, streaming music with smooth fades,
/// and named crossfading ambient loop channels.
/// </summary>
public sealed class AudioManager : IDisposable
{
    private const int VoicePoolSize = 8;
    private static readonly Logger _logger = new("AudioManager");

    private sealed class PooledSound : IDisposable
    {
        public Sound Master;
        public readonly Sound[] Voices = new Sound[VoicePoolSize];
        public readonly AudioBus[] VoiceBus = new AudioBus[VoicePoolSize];
        public readonly float[] VoiceBaseVolume = new float[VoicePoolSize];
        public int NextVoiceIndex;
        public bool IsLoaded;

        public void Dispose()
        {
            if (!IsLoaded || !Raylib.IsAudioDeviceReady())
                return;

            for (int i = 0; i < Voices.Length; i++)
            {
                if (Voices[i].Stream.Buffer != IntPtr.Zero)
                    Raylib.UnloadSoundAlias(Voices[i]);
                Voices[i] = default;
            }
            if (Master.Stream.Buffer != IntPtr.Zero)
                Raylib.UnloadSound(Master);
            Master = default;
            IsLoaded = false;
        }
    }

    private sealed class StreamingTrack : IDisposable
    {
        public string VfsPath = string.Empty;
        public AudioBus Bus = AudioBus.Music;
        public bool Loop = true;
        public float TargetVolume = 1.0f;
        public float CurrentFade = 1.0f;
        public float FadeTarget = 1.0f;
        public float FadeSpeed; // units/sec
        public bool StopWhenFadedOut;
        public bool HasGpuStream;
        public Music Stream;
        public GCHandle PinnedBytes;
        public bool HasPinnedBytes;

        public void Dispose()
        {
            if (HasGpuStream && Raylib.IsAudioDeviceReady())
            {
                Raylib.StopMusicStream(Stream);
                Raylib.UnloadMusicStream(Stream);
            }
            HasGpuStream = false;
            Stream = default;
            if (HasPinnedBytes && PinnedBytes.IsAllocated)
                PinnedBytes.Free();
            HasPinnedBytes = false;
        }
    }

    private readonly float[] _busVolumes = [0.85f, 0.90f, 0.60f, 0.70f, 0.80f];
    private readonly bool[] _busMuted = new bool[5];
    private readonly Dictionary<string, PooledSound> _soundCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StreamingTrack> _ambientChannels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Random _rng = new();

    private StreamingTrack? _musicTrack;
    private bool _audioDeviceInitializedByUs;
    private bool _enabled = true;

    private Vector3 _listenerPos = Vector3.Zero;
    private Vector3 _listenerForward = -Vector3.UnitZ;
    private Vector3 _listenerUp = Vector3.UnitY;

    public bool Enabled => _enabled;
    public bool IsDeviceReady => _enabled && Raylib.IsAudioDeviceReady();
    public int LoadedSoundCount => _soundCache.Count;
    public string? ActiveMusicPath => _musicTrack?.VfsPath;
    public int ActiveAmbientCount => _ambientChannels.Count;

    public AudioManager(EngineSettings? settings = null)
    {
        if (settings is not null)
            ApplySettings(settings);
    }

    public void ApplySettings(EngineSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _enabled = settings.AudioEnabled;
        SetBusVolume(AudioBus.Master, settings.MasterVolume);
        SetBusVolume(AudioBus.Sfx, settings.SfxVolume);
        SetBusVolume(AudioBus.Music, settings.MusicVolume);
        SetBusVolume(AudioBus.Ambient, settings.AmbientVolume);
        SetBusVolume(AudioBus.Ui, settings.UiVolume);
    }

    /// <summary>
    /// Initializes Raylib's miniaudio device if audio is enabled and a graphical window is ready.
    /// Safely no-ops in headless / unit-test runs.
    /// </summary>
    public bool TryInitializeDevice()
    {
        if (!_enabled || !Raylib.IsWindowReady())
            return false;

        if (Raylib.IsAudioDeviceReady())
            return true;

        try
        {
            Raylib.InitAudioDevice();
            _audioDeviceInitializedByUs = Raylib.IsAudioDeviceReady();
            if (_audioDeviceInitializedByUs)
                _logger.LogInfo("Audio device initialized.");
            return _audioDeviceInitializedByUs;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Audio device initialization failed (continuing muted): {ex.Message}");
            return false;
        }
    }

    public static bool TryParseBus(string? name, out AudioBus bus)
    {
        bus = AudioBus.Sfx;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        switch (name.Trim().ToLowerInvariant())
        {
            case "master": bus = AudioBus.Master; return true;
            case "sfx" or "sound" or "effects": bus = AudioBus.Sfx; return true;
            case "music" or "bgm": bus = AudioBus.Music; return true;
            case "ambient" or "ambience" or "env": bus = AudioBus.Ambient; return true;
            case "ui" or "gui": bus = AudioBus.Ui; return true;
            default: return false;
        }
    }

    public float GetBusVolume(AudioBus bus) => _busVolumes[(int)bus];

    public void SetBusVolume(AudioBus bus, float volume)
    {
        if (!float.IsFinite(volume)) return;
        _busVolumes[(int)bus] = Math.Clamp(volume, 0f, 1f);
        RefreshStreamingVolumes();
    }

    public bool IsMuted(AudioBus bus) => _busMuted[(int)bus];

    public void SetMuted(AudioBus bus, bool muted)
    {
        _busMuted[(int)bus] = muted;
        RefreshStreamingVolumes();
    }

    public float GetEffectiveBusGain(AudioBus bus)
    {
        if (!_enabled || _busMuted[(int)AudioBus.Master] || _busMuted[(int)bus])
            return 0f;

        float master = _busVolumes[(int)AudioBus.Master];
        return bus == AudioBus.Master ? master : master * _busVolumes[(int)bus];
    }

    /// <summary>
    /// Computes 3D distance attenuation [0..1] and Raylib stereo pan [0.05 right .. 0.50 center .. 0.95 left].
    /// Pure math helper (headless unit-testable).
    /// </summary>
    public static (float Gain, float Pan) ComputeSpatialAudio(
        Vector3 listenerPos,
        Vector3 listenerForward,
        Vector3 listenerUp,
        Vector3 sourcePos,
        float minDistance = 2.0f,
        float maxDistance = 36.0f)
    {
        float minD = MathF.Max(0.1f, minDistance);
        float maxD = MathF.Max(minD + 0.5f, maxDistance);

        var delta = sourcePos - listenerPos;
        float dist = delta.Length();
        if (dist >= maxD)
            return (0f, 0.5f);

        float gain;
        if (dist <= minD)
        {
            gain = 1f;
        }
        else
        {
            float t = (dist - minD) / (maxD - minD);
            float smooth = 1f - t;
            gain = smooth * smooth;
        }

        if (dist < 1e-4f)
            return (gain, 0.5f);

        var fwd = listenerForward.LengthSquared() > 1e-6f ? Vector3.Normalize(listenerForward) : -Vector3.UnitZ;
        var up = listenerUp.LengthSquared() > 1e-6f ? Vector3.Normalize(listenerUp) : Vector3.UnitY;
        var right = Vector3.Cross(fwd, up);
        if (right.LengthSquared() < 1e-6f)
            right = Vector3.UnitX;
        else
            right = Vector3.Normalize(right);

        float rightDot = Math.Clamp(Vector3.Dot(delta / dist, right), -1f, 1f);
        // Raylib SetSoundPan: 1.0 = full left, 0.5 = center, 0.0 = full right
        float pan = Math.Clamp(0.5f - (rightDot * 0.45f), 0.05f, 0.95f);
        return (gain, pan);
    }

    public void Update(float dt, Vector3 listenerPos, Vector3 listenerForward, Vector3 listenerUp)
    {
        _listenerPos = listenerPos;
        _listenerForward = listenerForward.LengthSquared() > 1e-6f ? Vector3.Normalize(listenerForward) : -Vector3.UnitZ;
        _listenerUp = listenerUp.LengthSquared() > 1e-6f ? Vector3.Normalize(listenerUp) : Vector3.UnitY;

        float safeDt = (dt > 0f && float.IsFinite(dt)) ? MathF.Min(dt, 0.25f) : 0f;

        if (_musicTrack is not null)
        {
            if (UpdateStreamingTrack(_musicTrack, safeDt))
            {
                _musicTrack.Dispose();
                _musicTrack = null;
            }
        }

        if (_ambientChannels.Count > 0)
        {
            List<string>? toRemove = null;
            foreach (var kv in _ambientChannels)
            {
                if (UpdateStreamingTrack(kv.Value, safeDt))
                {
                    kv.Value.Dispose();
                    toRemove ??= [];
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove is not null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    _ambientChannels.Remove(toRemove[i]);
            }
        }
    }

    public bool Preload(string vfsPath)
    {
        string normalized = NormalizeAudioPath(vfsPath);
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        if (!AssetLoader.Exists(normalized))
            return false;

        if (!IsDeviceReady)
            return true;

        return TryGetOrLoadSound(normalized, out _);
    }

    public bool Play(
        string vfsPath,
        float volume = 1.0f,
        float pitch = 1.0f,
        float pitchJitter = 0.0f,
        AudioBus bus = AudioBus.Sfx,
        float pan = 0.5f)
    {
        string normalized = NormalizeAudioPath(vfsPath);
        if (!_enabled || string.IsNullOrWhiteSpace(normalized))
            return false;

        if (!AssetLoader.Exists(normalized))
            return false;

        float finalGain = Math.Clamp(volume, 0f, 2f) * GetEffectiveBusGain(bus);
        if (finalGain <= 0.0005f)
            return true;

        if (!IsDeviceReady)
            return true;

        if (!TryGetOrLoadSound(normalized, out var pooled) || pooled is null)
            return false;

        int voiceIdx = AcquireVoiceIndex(pooled);
        var voice = pooled.Voices[voiceIdx];
        float baseVol = Math.Clamp(volume, 0f, 2f);
        pooled.VoiceBus[voiceIdx] = bus;
        pooled.VoiceBaseVolume[voiceIdx] = baseVol;

        float jitter = pitchJitter > 0.0001f ? (float)((_rng.NextDouble() * 2.0 - 1.0) * pitchJitter) : 0f;
        float finalPitch = Math.Clamp(pitch + jitter, 0.25f, 3.0f);

        Raylib.SetSoundVolume(voice, Math.Clamp(baseVol * GetEffectiveBusGain(bus), 0f, 1.5f));
        Raylib.SetSoundPitch(voice, finalPitch);
        Raylib.SetSoundPan(voice, Math.Clamp(pan, 0f, 1f));
        Raylib.PlaySound(voice);
        return true;
    }

    public bool Play3D(
        string vfsPath,
        Vector3 worldPosition,
        float volume = 1.0f,
        float pitch = 1.0f,
        float pitchJitter = 0.0f,
        float minDistance = 2.0f,
        float maxDistance = 36.0f,
        AudioBus bus = AudioBus.Sfx)
    {
        var (atten, pan) = ComputeSpatialAudio(_listenerPos, _listenerForward, _listenerUp, worldPosition, minDistance, maxDistance);
        if (atten <= 0.001f)
            return true;

        return Play(vfsPath, volume * atten, pitch, pitchJitter, bus, pan);
    }

    public bool PlayMusic(string vfsPath, float volume = 1.0f, bool loop = true, float fadeSeconds = 0.5f)
    {
        string normalized = NormalizeAudioPath(vfsPath);
        if (!_enabled || string.IsNullOrWhiteSpace(normalized) || !AssetLoader.Exists(normalized))
            return false;

        _musicTrack?.Dispose();
        _musicTrack = CreateStreamingTrack(normalized, AudioBus.Music, volume, loop, fadeSeconds);
        return _musicTrack is not null;
    }

    public void StopMusic(float fadeSeconds = 0.4f)
    {
        if (_musicTrack is null)
            return;

        if (fadeSeconds <= 0.01f)
        {
            _musicTrack.Dispose();
            _musicTrack = null;
            return;
        }

        _musicTrack.FadeTarget = 0f;
        _musicTrack.FadeSpeed = 1f / fadeSeconds;
        _musicTrack.StopWhenFadedOut = true;
    }

    public bool PlayAmbient(string channelId, string vfsPath, float volume = 1.0f, float fadeSeconds = 0.8f)
    {
        if (string.IsNullOrWhiteSpace(channelId))
            return false;

        string key = channelId.Trim();
        string normalized = NormalizeAudioPath(vfsPath);
        if (!_enabled || string.IsNullOrWhiteSpace(normalized) || !AssetLoader.Exists(normalized))
            return false;

        if (_ambientChannels.TryGetValue(key, out var existing))
            existing.Dispose();

        var track = CreateStreamingTrack(normalized, AudioBus.Ambient, volume, loop: true, fadeSeconds);
        if (track is null)
        {
            _ambientChannels.Remove(key);
            return false;
        }

        _ambientChannels[key] = track;
        return true;
    }

    public bool StopAmbient(string channelId, float fadeSeconds = 0.6f)
    {
        if (string.IsNullOrWhiteSpace(channelId) || !_ambientChannels.TryGetValue(channelId.Trim(), out var track))
            return false;

        if (fadeSeconds <= 0.01f)
        {
            track.Dispose();
            _ambientChannels.Remove(channelId.Trim());
            return true;
        }

        track.FadeTarget = 0f;
        track.FadeSpeed = 1f / fadeSeconds;
        track.StopWhenFadedOut = true;
        return true;
    }

    public void StopAll()
    {
        _musicTrack?.Dispose();
        _musicTrack = null;

        foreach (var ch in _ambientChannels.Values)
            ch.Dispose();
        _ambientChannels.Clear();

        if (Raylib.IsAudioDeviceReady())
        {
            foreach (var pooled in _soundCache.Values)
            {
                for (int i = 0; i < pooled.Voices.Length; i++)
                {
                    if (pooled.Voices[i].Stream.Buffer != IntPtr.Zero)
                        Raylib.StopSound(pooled.Voices[i]);
                }
            }
        }
    }

    [LuaBindingGroup("Audio")]
    [LuaBinding("Audio.Play", "path:string;opts?:any|nil", "boolean", "play.")]
    [LuaBinding("Audio.Play3D", "path:string;x:number;y:number;z:number;opts?:any|nil", "boolean", "play3 d.")]
    [LuaBinding("Audio.PlayMusic", "path:string;opts?:any|nil", "boolean", "play music.")]
    [LuaBinding("Audio.StopMusic", "fade?:number|nil", "void", "stop music.")]
    [LuaBinding("Audio.PlayAmbient", "channelId:string;path:string;opts?:any|nil", "boolean", "play ambient.")]
    [LuaBinding("Audio.StopAmbient", "channelId:string;fade?:number|nil", "boolean", "stop ambient.")]
    [LuaBinding("Audio.SetBusVolume", "busName:string;vol:number", "void", "set bus volume.")]
    [LuaBinding("Audio.GetBusVolume", "busName:string", "number", "get bus volume.")]
    [LuaBinding("Audio.SetMuted", "busName:string;muted:boolean", "void", "set muted.")]
    [LuaBinding("Audio.IsMuted", "busName:string", "boolean", "is muted.")]
    [LuaBinding("Audio.Preload", "vfsPath:string", "boolean", "preload.")]
    [LuaBinding("Audio.StopAll", "", "void", "stop all.")]
    [LuaBinding("Audio.GetState", "", "any", "get state.")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);

        lua.RegisterFunction("Audio.Play", new Func<string, DynValue?, bool>((path, opts) =>
        {
            float vol = 1f, pitch = 1f, jitter = 0f, pan = 0.5f;
            var bus = AudioBus.Sfx;
            ReadPlayOpts(opts, ref vol, ref pitch, ref jitter, ref bus, ref pan);
            return Play(path, vol, pitch, jitter, bus, pan);
        }));

        lua.RegisterFunction("Audio.Play3D", new Func<string, double, double, double, DynValue?, bool>((path, x, y, z, opts) =>
        {
            float vol = 1f, pitch = 1f, jitter = 0f, pan = 0.5f;
            float minDist = 2.0f, maxDist = 36.0f;
            var bus = AudioBus.Sfx;
            ReadPlayOpts(opts, ref vol, ref pitch, ref jitter, ref bus, ref pan, ref minDist, ref maxDist);
            return Play3D(path, new Vector3((float)x, (float)y, (float)z), vol, pitch, jitter, minDist, maxDist, bus);
        }));

        lua.RegisterFunction("Audio.PlayMusic", new Func<string, DynValue?, bool>((path, opts) =>
        {
            float vol = 1f, fade = 0.5f;
            bool loop = true;
            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var v = t.Get("volume"); if (v.Type == DataType.Number) vol = (float)v.Number;
                var f = t.Get("fade"); if (f.Type == DataType.Number) fade = (float)f.Number;
                var l = t.Get("loop"); if (!l.IsNil()) loop = l.CastToBool();
            }
            return PlayMusic(path, vol, loop, fade);
        }));

        lua.RegisterFunction("Audio.StopMusic", new Action<double?>(fade => StopMusic((float)(fade ?? 0.4))));

        lua.RegisterFunction("Audio.PlayAmbient", new Func<string, string, DynValue?, bool>((channelId, path, opts) =>
        {
            float vol = 1f, fade = 0.8f;
            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var v = t.Get("volume"); if (v.Type == DataType.Number) vol = (float)v.Number;
                var f = t.Get("fade"); if (f.Type == DataType.Number) fade = (float)f.Number;
            }
            return PlayAmbient(channelId, path, vol, fade);
        }));

        lua.RegisterFunction("Audio.StopAmbient", new Func<string, double?, bool>((channelId, fade) =>
            StopAmbient(channelId, (float)(fade ?? 0.6))));

        lua.RegisterFunction("Audio.SetBusVolume", new Action<string, double>((busName, vol) =>
        {
            if (TryParseBus(busName, out var bus))
                SetBusVolume(bus, (float)vol);
        }));

        lua.RegisterFunction("Audio.GetBusVolume", new Func<string, double>(busName =>
            TryParseBus(busName, out var bus) ? GetBusVolume(bus) : 0.0));

        lua.RegisterFunction("Audio.SetMuted", new Action<string, bool>((busName, muted) =>
        {
            if (TryParseBus(busName, out var bus))
                SetMuted(bus, muted);
        }));

        lua.RegisterFunction("Audio.IsMuted", new Func<string, bool>(busName =>
            TryParseBus(busName, out var bus) && IsMuted(bus)));

        lua.RegisterFunction("Audio.Preload", new Func<string, bool>(Preload));
        lua.RegisterFunction("Audio.StopAll", new Action(StopAll));

        lua.RegisterFunction("Audio.GetState", new Func<DynValue>(() =>
        {
            var tbl = lua.CreateTable();
            tbl["enabled"] = _enabled;
            tbl["deviceReady"] = IsDeviceReady;
            tbl["loadedSounds"] = LoadedSoundCount;
            tbl["activeMusic"] = ActiveMusicPath ?? string.Empty;
            tbl["activeAmbients"] = ActiveAmbientCount;
            tbl["master"] = GetBusVolume(AudioBus.Master);
            tbl["sfx"] = GetBusVolume(AudioBus.Sfx);
            tbl["music"] = GetBusVolume(AudioBus.Music);
            tbl["ambient"] = GetBusVolume(AudioBus.Ambient);
            tbl["ui"] = GetBusVolume(AudioBus.Ui);
            return DynValue.NewTable(tbl);
        }));
    }

    private bool TryGetOrLoadSound(string normalizedVfsPath, out PooledSound? pooled)
    {
        if (_soundCache.TryGetValue(normalizedVfsPath, out pooled))
            return pooled.IsLoaded;

        pooled = null;
        if (!IsDeviceReady)
            return false;

        try
        {
            byte[] bytes = AssetLoader.ReadAllBytes(normalizedVfsPath);
            if (bytes.Length == 0)
                return false;

            string ext = Path.GetExtension(normalizedVfsPath);
            if (string.IsNullOrWhiteSpace(ext))
                ext = ".wav";

            var wave = Raylib.LoadWaveFromMemory(ext, bytes);
            if (!Raylib.IsWaveValid(wave))
                return false;

            var master = Raylib.LoadSoundFromWave(wave);
            Raylib.UnloadWave(wave);

            if (master.Stream.Buffer == IntPtr.Zero)
                return false;

            var entry = new PooledSound { Master = master, IsLoaded = true };
            for (int i = 0; i < entry.Voices.Length; i++)
                entry.Voices[i] = Raylib.LoadSoundAlias(master);

            _soundCache[normalizedVfsPath] = entry;
            pooled = entry;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to load audio '{normalizedVfsPath}': {ex.Message}");
            return false;
        }
    }

    private static int AcquireVoiceIndex(PooledSound pooled)
    {
        for (int i = 0; i < pooled.Voices.Length; i++)
        {
            int idx = (pooled.NextVoiceIndex + i) % pooled.Voices.Length;
            if (!Raylib.IsSoundPlaying(pooled.Voices[idx]))
            {
                pooled.NextVoiceIndex = (idx + 1) % pooled.Voices.Length;
                return idx;
            }
        }

        int fallback = pooled.NextVoiceIndex;
        pooled.NextVoiceIndex = (fallback + 1) % pooled.Voices.Length;
        return fallback;
    }

    private unsafe StreamingTrack? CreateStreamingTrack(
        string normalizedVfsPath,
        AudioBus bus,
        float volume,
        bool loop,
        float fadeSeconds)
    {
        var track = new StreamingTrack
        {
            VfsPath = normalizedVfsPath,
            Bus = bus,
            Loop = loop,
            TargetVolume = Math.Clamp(volume, 0f, 2f),
            CurrentFade = fadeSeconds > 0.01f ? 0f : 1f,
            FadeTarget = 1f,
            FadeSpeed = fadeSeconds > 0.01f ? (1f / fadeSeconds) : 0f,
        };

        if (!IsDeviceReady)
            return track;

        try
        {
            byte[] bytes = AssetLoader.ReadAllBytes(normalizedVfsPath);
            if (bytes.Length == 0)
                return null;

            string ext = Path.GetExtension(normalizedVfsPath);
            if (string.IsNullOrWhiteSpace(ext))
                ext = ".ogg";

            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var extBytes = System.Text.Encoding.UTF8.GetBytes(ext + "\0");
                Music music;
                fixed (byte* extPtr = extBytes)
                {
                    music = Raylib.LoadMusicStreamFromMemory((sbyte*)extPtr, (byte*)handle.AddrOfPinnedObject(), bytes.Length);
                }

                if (music.Stream.Buffer == IntPtr.Zero)
                {
                    handle.Free();
                    return null;
                }

                music.Looping = loop;
                track.Stream = music;
                track.HasGpuStream = true;
                track.PinnedBytes = handle;
                track.HasPinnedBytes = true;

                Raylib.SetMusicVolume(track.Stream, track.TargetVolume * track.CurrentFade * GetEffectiveBusGain(bus));
                Raylib.PlayMusicStream(track.Stream);
                return track;
            }
            catch
            {
                if (handle.IsAllocated)
                    handle.Free();
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to stream audio '{normalizedVfsPath}': {ex.Message}");
            track.Dispose();
            return null;
        }
    }

    private bool UpdateStreamingTrack(StreamingTrack track, float dt)
    {
        if (track.FadeSpeed > 0f && dt > 0f)
        {
            if (track.CurrentFade < track.FadeTarget)
                track.CurrentFade = MathF.Min(track.FadeTarget, track.CurrentFade + (track.FadeSpeed * dt));
            else if (track.CurrentFade > track.FadeTarget)
                track.CurrentFade = MathF.Max(track.FadeTarget, track.CurrentFade - (track.FadeSpeed * dt));
        }

        if (track.HasGpuStream && Raylib.IsAudioDeviceReady())
        {
            Raylib.UpdateMusicStream(track.Stream);
            Raylib.SetMusicVolume(track.Stream, Math.Clamp(track.TargetVolume * track.CurrentFade * GetEffectiveBusGain(track.Bus), 0f, 1.5f));
        }

        return track.StopWhenFadedOut && track.CurrentFade <= 0.001f;
    }

    private void RefreshStreamingVolumes()
    {
        if (!Raylib.IsAudioDeviceReady())
            return;

        if (_musicTrack is { HasGpuStream: true })
            Raylib.SetMusicVolume(_musicTrack.Stream, Math.Clamp(_musicTrack.TargetVolume * _musicTrack.CurrentFade * GetEffectiveBusGain(_musicTrack.Bus), 0f, 1.5f));

        foreach (var ch in _ambientChannels.Values)
        {
            if (ch.HasGpuStream)
                Raylib.SetMusicVolume(ch.Stream, Math.Clamp(ch.TargetVolume * ch.CurrentFade * GetEffectiveBusGain(ch.Bus), 0f, 1.5f));
        }

        // Also update every currently-playing pooled SFX/UI voice so live mute & volume sliders
        // immediately take effect on active playback, not just subsequent plays.
        foreach (var pooled in _soundCache.Values)
        {
            if (!pooled.IsLoaded) continue;
            for (int i = 0; i < pooled.Voices.Length; i++)
            {
                var voice = pooled.Voices[i];
                if (voice.Stream.Buffer != IntPtr.Zero && Raylib.IsSoundPlaying(voice))
                {
                    float eff = Math.Clamp(pooled.VoiceBaseVolume[i] * GetEffectiveBusGain(pooled.VoiceBus[i]), 0f, 1.5f);
                    Raylib.SetSoundVolume(voice, eff);
                }
            }
        }
    }

    private static string NormalizeAudioPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        string cleaned = path.Trim().Replace('\\', '/').TrimStart('/');
        if (cleaned.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned["Assets/".Length..];
        return cleaned;
    }

    private static void ReadPlayOpts(
        DynValue? opts,
        ref float volume,
        ref float pitch,
        ref float pitchJitter,
        ref AudioBus bus,
        ref float pan)
    {
        float dummyMin = 2f, dummyMax = 36f;
        ReadPlayOpts(opts, ref volume, ref pitch, ref pitchJitter, ref bus, ref pan, ref dummyMin, ref dummyMax);
    }

    private static void ReadPlayOpts(
        DynValue? opts,
        ref float volume,
        ref float pitch,
        ref float pitchJitter,
        ref AudioBus bus,
        ref float pan,
        ref float minDistance,
        ref float maxDistance)
    {
        if (opts is null || opts.Type != DataType.Table || opts.Table is null)
            return;

        var t = opts.Table;
        var v = t.Get("volume"); if (v.Type == DataType.Number) volume = (float)v.Number;
        var p = t.Get("pitch"); if (p.Type == DataType.Number) pitch = (float)p.Number;
        var j = t.Get("pitchJitter"); if (j.Type == DataType.Number) pitchJitter = MathF.Max(0f, (float)j.Number);
        var pn = t.Get("pan"); if (pn.Type == DataType.Number) pan = (float)pn.Number;
        var b = t.Get("bus"); if (b.Type == DataType.String && TryParseBus(b.String, out var parsedBus)) bus = parsedBus;
        var mn = t.Get("minDistance"); if (mn.Type == DataType.Number) minDistance = (float)mn.Number;
        var mx = t.Get("maxDistance"); if (mx.Type == DataType.Number) maxDistance = (float)mx.Number;
    }

    public void Dispose()
    {
        StopAll();
        foreach (var pooled in _soundCache.Values)
            pooled.Dispose();
        _soundCache.Clear();

        if (_audioDeviceInitializedByUs && Raylib.IsAudioDeviceReady())
            Raylib.CloseAudioDevice();
        _audioDeviceInitializedByUs = false;
    }
}
