using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using VvvfSimulator.Generation;
using VvvfSimulator.Vvvf.Modulation;
using YamlDotNet.Serialization;
using static VvvfSimulator.Data.Vvvf.Struct;
using static VvvfSimulator.Data.Vvvf.Struct.PulseControl;
using static VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// 起動時にスイッチング角データ(.bin)を読み込む
CustomPwmPresets.Load();

// Render無料枠のメモリ保護のため音声生成を直列化
var genLock = new SemaphoreSlim(1, 1);

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

// デフォルトのサンプル設定をYAML形式で返す
app.MapGet("/api/defaults", () =>
{
    var serializer = new Serializer();
    var vvvf = SamplePresets.CreateSampleVvvf();
    var baseFreq = SamplePresets.CreateSampleBaseFrequency();
    var train = SamplePresets.CreateSampleTrainAudio();

    return Results.Ok(new
    {
        vvvfYaml = serializer.Serialize(vvvf),
        baseFreqYaml = serializer.Serialize(baseFreq),
        trainYaml = serializer.Serialize(train)
    });
});

// 音声(.wav)を生成して返す
app.MapPost("/api/generate", async (GenerateRequest req) =>
{
    await genLock.WaitAsync();
    string outPath = Path.Combine(Path.GetTempPath(), $"vvvf-{Guid.NewGuid():N}.wav");

    try
    {
        var deserializer = new Deserializer();

        var vvvf = string.IsNullOrWhiteSpace(req.VvvfYaml)
            ? SamplePresets.CreateSampleVvvf()
            : deserializer.Deserialize<VvvfSimulator.Data.Vvvf.Struct>(new StringReader(req.VvvfYaml));

        var baseFreq = string.IsNullOrWhiteSpace(req.BaseFreqYaml)
            ? SamplePresets.CreateSampleBaseFrequency()
            : deserializer.Deserialize<VvvfSimulator.Data.BaseFrequency.Struct>(new StringReader(req.BaseFreqYaml));

        var train = string.IsNullOrWhiteSpace(req.TrainYaml)
            ? SamplePresets.CreateSampleTrainAudio()
            : deserializer.Deserialize<VvvfSimulator.Data.TrainAudio.Struct>(new StringReader(req.TrainYaml));

        if (baseFreq.Points == null || baseFreq.Points.Count == 0)
            return Results.BadRequest(new { error = "BaseFrequency の Points が空です。" });

        // 総時間が長すぎる場合の安全制限（最大120秒）
        double totalDuration = 0;
        foreach (var p in baseFreq.Points)
        {
            if (p.Duration > 0) totalDuration += p.Duration;
        }
        if (totalDuration <= 0 || totalDuration > 120)
            return Results.BadRequest(new { error = $"走行時間（現在 {totalDuration:F1} 秒）は 0〜120 秒の範囲にしてください。" });

        int samplingFreq = Math.Clamp(req.SamplingFrequency <= 0 ? 96000 : req.SamplingFrequency, 44100, 192000);
        var compiledBaseFreq = baseFreq.GetCompiled();
        var genParam = new GenerateCommon.GenerationParameter(compiledBaseFreq, vvvf, train);

        switch (req.Mode?.ToLowerInvariant())
        {
            case "vvvf_line":
                VvvfSimulator.Generation.Audio.VvvfSound.Audio.ExportWavLine(genParam, samplingFreq, false, outPath);
                break;
            case "vvvf_phase_current":
                VvvfSimulator.Generation.Audio.VvvfSound.Audio.ExportWavPhaseCurrent(genParam, samplingFreq, false, outPath);
                break;
            case "train":
            default:
                VvvfSimulator.Generation.Audio.TrainSound.Audio.ExportWavFile(genParam, samplingFreq, false, outPath);
                break;
        }

        if (!File.Exists(outPath))
            return Results.Problem("WAVファイルの生成に失敗しました。");

        byte[] wavBytes = await File.ReadAllBytesAsync(outPath);
        return Results.File(wavBytes, "audio/wav", $"vvvf_{req.Mode ?? "train"}.wav");
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        if (File.Exists(outPath))
        {
            try { File.Delete(outPath); } catch { }
        }
        genLock.Release();
    }
});

var port = Environment.GetEnvironmentVariable("PORT") ?? "10000";
app.Run($"http://0.0.0.0:{port}");

public record GenerateRequest(
    string? Mode,
    int SamplingFrequency,
    string? VvvfYaml,
    string? BaseFreqYaml,
    string? TrainYaml
);

public static class SamplePresets
{
    public static VvvfSimulator.Data.Vvvf.Struct CreateSampleVvvf()
    {
        List<PulseControl> CreateStandardPattern() =>
        [
            new PulseControl
            {
                ControlFrequencyFrom = 0,
                PulseMode = new Pulse
                {
                    PulseType = PulseTypeName.ASYNC,
                    PulseCount = 1,
                    BaseWave = BaseWaveType.Sine
                },
                Amplitude = new AmplitudeValue
                {
                    Default = new AmplitudeValue.Parameter
                    {
                        Mode = AmplitudeValue.Parameter.ValueMode.Linear,
                        StartFrequency = 0,
                        StartAmplitude = 0.05,
                        EndFrequency = 20,
                        EndAmplitude = 0.50,
                        MaxAmplitude = 1.0,
                        CutOffAmplitude = 0
                    }
                },
                AsyncModulationData = new AsyncControl
                {
                    CarrierWaveData = new AsyncControl.CarrierFrequency
                    {
                        Mode = AsyncControl.CarrierFrequency.ValueMode.Const,
                        Constant = 1000
                    },
                    RandomData = new AsyncControl.RandomModulation
                    {
                        Range = new AsyncControl.RandomModulation.Parameter { Mode = AsyncControl.RandomModulation.Parameter.ValueMode.Const, Constant = 60 },
                        Interval = new AsyncControl.RandomModulation.Parameter { Mode = AsyncControl.RandomModulation.Parameter.ValueMode.Const, Constant = 1 }
                    }
                }
            },
            new PulseControl
            {
                ControlFrequencyFrom = 20,
                PulseMode = new Pulse
                {
                    PulseType = PulseTypeName.ASYNC,
                    PulseCount = 1,
                    BaseWave = BaseWaveType.Sine
                },
                Amplitude = new AmplitudeValue
                {
                    Default = new AmplitudeValue.Parameter
                    {
                        Mode = AmplitudeValue.Parameter.ValueMode.Linear,
                        StartFrequency = 20,
                        StartAmplitude = 0.50,
                        EndFrequency = 40,
                        EndAmplitude = 0.85,
                        MaxAmplitude = 1.0,
                        CutOffAmplitude = 0
                    }
                },
                AsyncModulationData = new AsyncControl
                {
                    CarrierWaveData = new AsyncControl.CarrierFrequency
                    {
                        Mode = AsyncControl.CarrierFrequency.ValueMode.Moving,
                        MovingValue = new FunctionValue
                        {
                            Type = FunctionValue.FunctionType.Proportional,
                            Start = 20,
                            StartValue = 1000,
                            End = 40,
                            EndValue = 2200
                        }
                    }
                }
            },
            new PulseControl
            {
                ControlFrequencyFrom = 40,
                PulseMode = new Pulse
                {
                    PulseType = PulseTypeName.SYNC,
                    PulseCount = 3,
                    Alternative = PulseAlternative.Default,
                    BaseWave = BaseWaveType.Sine
                },
                Amplitude = new AmplitudeValue
                {
                    Default = new AmplitudeValue.Parameter
                    {
                        Mode = AmplitudeValue.Parameter.ValueMode.Linear,
                        StartFrequency = 40,
                        StartAmplitude = 0.85,
                        EndFrequency = 50,
                        EndAmplitude = 1.0,
                        MaxAmplitude = 1.0,
                        CutOffAmplitude = 0
                    }
                }
            },
            new PulseControl
            {
                ControlFrequencyFrom = 50,
                PulseMode = new Pulse
                {
                    PulseType = PulseTypeName.SYNC,
                    PulseCount = 1,
                    Alternative = PulseAlternative.Default,
                    BaseWave = BaseWaveType.Sine
                },
                Amplitude = new AmplitudeValue
                {
                    Default = new AmplitudeValue.Parameter
                    {
                        Mode = AmplitudeValue.Parameter.ValueMode.Linear,
                        StartFrequency = 50,
                        StartAmplitude = 1.0,
                        EndFrequency = 70,
                        EndAmplitude = 1.0,
                        MaxAmplitude = 1.0,
                        CutOffAmplitude = 0
                    }
                }
            }
        ];

        var vvvf = new VvvfSimulator.Data.Vvvf.Struct
        {
            Level = 2,
            AcceleratePattern = CreateStandardPattern(),
            BrakingPattern = CreateStandardPattern()
        };
        VvvfSimulator.Data.Vvvf.Util.SetFreeRunModulationIndexToZero(vvvf);
        VvvfSimulator.Data.Vvvf.Util.SetFreeRunEndAmplitudeContinuous(vvvf);
        return vvvf;
    }

    public static VvvfSimulator.Data.BaseFrequency.Struct CreateSampleBaseFrequency() => new()
    {
        Points =
        [
            new VvvfSimulator.Data.BaseFrequency.Struct.Point { Order = 0, Rate = 10, Duration = 7, Brake = false, PowerOn = true },
            new VvvfSimulator.Data.BaseFrequency.Struct.Point { Order = 1, Rate = 0, Duration = 2, Brake = false, PowerOn = false },
            new VvvfSimulator.Data.BaseFrequency.Struct.Point { Order = 2, Rate = 10, Duration = 7, Brake = true, PowerOn = true },
        ]
    };

    public static VvvfSimulator.Data.TrainAudio.Struct CreateSampleTrainAudio()
    {
        var train = new VvvfSimulator.Data.TrainAudio.Struct();
        train.SetCalculatedGearHarmonic(15, 85);
        return train;
    }
}
