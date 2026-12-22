using System;
using System.Collections.Generic;
using SoundVault.App.Services;

namespace SoundVault.App.Audio.Effects;

/// <summary>
/// 现有 5 个能力的包装（E1 阶段）：音高 / 变速 / 滤波 / 单声道 / 反向。
/// DSP 全部复用 <see cref="AudioProcess"/> 里已有的实现，一行逻辑都不重写。
/// </summary>
public static class LegacyEffects
{
    // ── 音高 ────────────────────────────────────────────────
    public sealed class PitchEffect : IEffect
    {
        public string Id => "pitch";
        public string DisplayName => "音高";
        public bool Enabled { get; set; } = true;
        public bool HasState => false;
        public int LatencySamples => 0;

        public double Semitones = 0;
        public bool IntOnly = false;

        public IReadOnlyList<EffectParam> Params { get; } = new[]
        {
            new EffectParam { Key = "semitones", Label = "半音", Min = -24, Max = 24, Default = 0, Step = 0.01, Unit = "st",
                Tooltip = "推子拖动，或直接填数字（可填 0.37 这种小数）" },
            new EffectParam { Key = "intOnly", Label = "整半音", Kind = ParamKind.Bool, Default = 0,
                Tooltip = "锁定为整数半音" },
            new EffectParam { Key = "formant", Label = "共振峰保留", Kind = ParamKind.Bool, Default = 0,
                Tooltip = "实验性：未实现。音效用途一般不保留（让共振体一起变）" }
        };

        public EffectBuffer Process(EffectBuffer input)
        {
            if (Math.Abs(Semitones) < 0.001) return input.Clone();

            var s = Interleave.Combine(input);
            double r = Math.Pow(2, Semitones / 12.0);
            var stretched = AudioProcess.Wsola(s, 2, input.SampleRate, r);
            var resampled = AudioProcess.Resample(stretched, 2, r);

            var (l, rr) = Interleave.Split(resampled, input.SampleRate);
            return new EffectBuffer(l, rr, input.SampleRate).Resize(input.Frames);
        }

        public void Reset() { }

        public EffectRecipeItem Save() => new()
        {
            Id = Id, Enabled = Enabled,
            P = new Dictionary<string, string>
            {
                ["semitones"] = Fmt.D(Semitones),
                ["intOnly"] = Fmt.B(IntOnly)
            }
        };

        public void Load(EffectRecipeItem item)
        {
            Enabled = item.Enabled;
            if (item.P.TryGetValue("semitones", out var v) &&
                double.TryParse(v, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d))
                Semitones = Math.Clamp(d, -24, 24);

            if (item.P.TryGetValue("intOnly", out var io)) IntOnly = io == "1";
            if (IntOnly) Semitones = Math.Round(Semitones);
        }
    }

    // ── 变速 ────────────────────────────────────────────────
    public sealed class SpeedEffect : IEffect
    {
        public string Id => "speed";
        public string DisplayName => "变速";
        public bool Enabled { get; set; } = true;
        public bool HasState => false;
        public int LatencySamples => 0;

        public double Speed = 1.0;
        public bool KeepPitch = true;

        public IReadOnlyList<EffectParam> Params { get; } = new[]
        {
            new EffectParam { Key = "speed", Label = "倍率", Min = 0.25, Max = 4, Default = 1, Step = 0.01, Unit = "×" },
            new EffectParam { Key = "keepPitch", Label = "保持音高", Kind = ParamKind.Bool, Default = 1 }
        };

        public EffectBuffer Process(EffectBuffer input)
        {
            if (Math.Abs(Speed - 1) < 0.001) return input.Clone();

            var s = Interleave.Combine(input);
            var processed = AudioProcess.Wsola(s, 2, input.SampleRate, 1.0 / Speed);

            var (l, r) = Interleave.Split(processed, input.SampleRate);
            return new EffectBuffer(l, r, input.SampleRate);
        }

        public void Reset() { }

        public EffectRecipeItem Save() => new()
        {
            Id = Id, Enabled = Enabled,
            P = new Dictionary<string, string>
            {
                ["speed"] = Fmt.D(Speed),
                ["keepPitch"] = Fmt.B(KeepPitch)
            }
        };

        public void Load(EffectRecipeItem item)
        {
            Enabled = item.Enabled;
            if (item.P.TryGetValue("speed", out var v) &&
                double.TryParse(v, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d))
                Speed = Math.Clamp(d, 0.25, 4);
        }
    }

    // ── 滤波（高通 + 低通合成一块）──────────────────────────
    public sealed class FilterEffect : IEffect
    {
        public string Id => "filter";
        public string DisplayName => "滤波";
        public bool Enabled { get; set; } = true;
        public bool HasState => false;
        public int LatencySamples => 0;

        public double HighPassHz = 0;
        public double LowPassHz = 0;

        public IReadOnlyList<EffectParam> Params { get; } = new[]
        {
            new EffectParam { Key = "hp", Label = "高通", Min = 0, Max = 8000, Default = 0, Step = 1, Unit = "Hz", LogScale = true,
                Tooltip = "只让高于这个频率的通过（0 = 关）" },
            new EffectParam { Key = "lp", Label = "低通", Min = 0, Max = 20000, Default = 0, Step = 1, Unit = "Hz", LogScale = true,
                Tooltip = "只让低于这个频率的通过（0 = 关）" }
        };

        public EffectBuffer Process(EffectBuffer input)
        {
            if (HighPassHz <= 0 && LowPassHz <= 0) return input.Clone();

            var s = Interleave.Combine(input);

            if (HighPassHz > 0) s = AudioProcess.Biquad(s, 2, input.SampleRate, HighPassHz, highPass: true);
            if (LowPassHz > 0) s = AudioProcess.Biquad(s, 2, input.SampleRate, LowPassHz, highPass: false);

            var (l, r) = Interleave.Split(s, input.SampleRate);
            return new EffectBuffer(l, r, input.SampleRate).Resize(input.Frames);
        }

        public void Reset() { }

        public EffectRecipeItem Save() => new()
        {
            Id = Id, Enabled = Enabled,
            P = new Dictionary<string, string>
            {
                ["hp"] = Fmt.D(HighPassHz),
                ["lp"] = Fmt.D(LowPassHz)
            }
        };

        public void Load(EffectRecipeItem item)
        {
            Enabled = item.Enabled;
            if (item.P.TryGetValue("hp", out var a) &&
                double.TryParse(a, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var hp))
                HighPassHz = Math.Clamp(hp, 0, 8000);

            if (item.P.TryGetValue("lp", out var b) &&
                double.TryParse(b, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var lp))
                LowPassHz = Math.Clamp(lp, 0, 20000);
        }
    }

    // ── 单声道 ──────────────────────────────────────────────
    public sealed class MonoEffect : IEffect
    {
        public string Id => "mono";
        public string DisplayName => "单声道";
        public bool Enabled { get; set; } = true;
        public bool HasState => false;
        public int LatencySamples => 0;

        public int Mode = 0;   // 0 求和 / 1 仅左 / 2 仅右

        public IReadOnlyList<EffectParam> Params { get; } = new[]
        {
            new EffectParam { Key = "mode", Label = "模式", Kind = ParamKind.Choice, Default = 0,
                Choices = new[] { "求和", "仅左", "仅右" } }
        };

        public EffectBuffer Process(EffectBuffer input)
        {
            var n = input.Frames;
            var m = new float[n];

            for (int i = 0; i < n; i++)
            {
                m[i] = Mode switch
                {
                    1 => input.L[i],
                    2 => input.R[i],
                    _ => (input.L[i] + input.R[i]) * 0.5f
                };
            }

            var copy = new float[n];
            Array.Copy(m, copy, n);
            return new EffectBuffer(m, copy, input.SampleRate);
        }

        public void Reset() { }

        public EffectRecipeItem Save() => new()
        {
            Id = Id, Enabled = Enabled,
            P = new Dictionary<string, string> { ["mode"] = Mode.ToString() }
        };

        public void Load(EffectRecipeItem item)
        {
            Enabled = item.Enabled;
            if (item.P.TryGetValue("mode", out var v) && int.TryParse(v, out var m))
                Mode = Math.Clamp(m, 0, 2);
        }
    }

    // ── 反向 ────────────────────────────────────────────────
    public sealed class ReverseEffect : IEffect
    {
        public string Id => "reverse";
        public string DisplayName => "反向";
        public bool Enabled { get; set; } = true;
        public bool HasState => false;
        public int LatencySamples => 0;

        public IReadOnlyList<EffectParam> Params { get; } = Array.Empty<EffectParam>();

        public EffectBuffer Process(EffectBuffer input)
        {
            var n = input.Frames;
            var l = new float[n];
            var r = new float[n];

            for (int i = 0; i < n; i++)
            {
                l[i] = input.L[n - 1 - i];
                r[i] = input.R[n - 1 - i];
            }

            return new EffectBuffer(l, r, input.SampleRate);
        }

        public void Reset() { }

        public EffectRecipeItem Save() => new() { Id = Id, Enabled = Enabled };

        public void Load(EffectRecipeItem item) => Enabled = item.Enabled;
    }
}

/// <summary>双声道 float 与非交错数组之间的转换（现有 DSP 用的是交错单数组）。</summary>
public static class Interleave
{
    public static float[] Combine(EffectBuffer buf)
    {
        var n = buf.Frames;
        var s = new float[n * 2];

        for (int i = 0; i < n; i++)
        {
            s[i * 2] = buf.L[i];
            s[i * 2 + 1] = buf.R[i];
        }

        return s;
    }

    public static (float[] L, float[] R) Split(float[] interleaved, int sampleRate)
    {
        int frames = interleaved.Length / 2;
        var l = new float[frames];
        var r = new float[frames];

        for (int i = 0; i < frames; i++)
        {
            l[i] = interleaved[i * 2];
            r[i] = interleaved[i * 2 + 1];
        }

        return (l, r);
    }
}
