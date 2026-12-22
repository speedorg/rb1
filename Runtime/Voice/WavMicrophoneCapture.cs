using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Dissonance.Audio.Capture;
using NAudio.Wave;
using UnityEngine;

/// Dissonance microphone replacement: plays a recorded speech clip (16-bit PCM WAV, 48 kHz mono) in real time,
/// silence otherwise. No audio device needed, so it runs headless.
public class WavMicrophoneCapture : MonoBehaviour, IMicrophoneCapture
{
    public float[] Clip = Array.Empty<float>();
    readonly List<IMicrophoneSubscriber> _subs = new List<IMicrophoneSubscriber>();
    readonly WaveFormat _format = new WaveFormat(48000, 1);
    readonly float[] _buf = new float[4800];
    readonly Stopwatch _clock = new Stopwatch();
    long _emitted;
    int _pos = -1;

    public bool IsRecording { get; private set; }
    public string Device => "wav";
    public TimeSpan Latency => TimeSpan.Zero;
    public bool Playing => _pos >= 0;

    public static float[] LoadWav(string path)
    {
        var b = File.ReadAllBytes(path);
        int o = 12; int dataOff = -1, dataLen = 0;
        while (o + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, o, 4);
            int len = BitConverter.ToInt32(b, o + 4);
            if (id == "data") { dataOff = o + 8; dataLen = Math.Min(len, b.Length - dataOff); break; }
            o += 8 + len + (len & 1);
        }
        var s = new float[dataLen / 2];
        for (int i = 0; i < s.Length; i++) s[i] = BitConverter.ToInt16(b, dataOff + 2 * i) / 32768f;
        return s;
    }

    /// Start the clip from its beginning.
    public void Play() => _pos = 0;
    public void Stop() => _pos = -1;

    public WaveFormat StartCapture(string name)
    {
        IsRecording = true;
        _clock.Restart(); _emitted = 0;
        return _format;
    }

    public void StopCapture() { IsRecording = false; _clock.Stop(); }
    public void Subscribe(IMicrophoneSubscriber listener) => _subs.Add(listener);
    public bool Unsubscribe(IMicrophoneSubscriber listener) => _subs.Remove(listener);

    public bool UpdateSubscribers()
    {
        if (!IsRecording) return false;
        long due = (long)(_clock.Elapsed.TotalSeconds * 48000) - _emitted;
        if (due > 48000) { _emitted += due - 4800; due = 4800; } // after a stall, do not burst more than 100 ms
        while (due > 0)
        {
            int n = (int)Math.Min(due, _buf.Length);
            for (int i = 0; i < n; i++)
            {
                if (_pos >= 0 && _pos < Clip.Length) _buf[i] = Clip[_pos++];
                else { _buf[i] = 0; if (_pos >= Clip.Length) _pos = -1; }
            }
            var seg = new ArraySegment<float>(_buf, 0, n);
            for (int s = 0; s < _subs.Count; s++) _subs[s].ReceiveMicrophoneData(seg, _format);
            _emitted += n; due -= n;
        }
        return false;
    }
}
