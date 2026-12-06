using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using VvvfSimulator.Generation;
using VvvfSimulator.Vvvf.Modulation;
using VvvfSimulator.Web;
using YamlDotNet.Serialization;
using static VvvfSimulator.Data.Vvvf.Struct;
using static VvvfSimulator.Data.Vvvf.Struct.PulseControl;
using static VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

CustomPwmPresets.Load();

var genLock = new SemaphoreSlim(1, 1);

app.UseWebSockets();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/defaults", () =>
{
    var serializer = new Serializer();
    return Results.Ok(new
    {
        vvvfYaml = serializer.Serialize(SamplePresets.CreateSampleVvvf()),
        baseFreqYaml = serializer.Serialize(SamplePresets.CreateSampleBaseFrequency()),
        trainYaml = serializer.Serialize(SamplePresets.CreateSampleTrainAudio())
    });
});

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

        double totalDuration = 0;
        foreach (var p in baseFreq.Points)
            if (p.Duration > 0) totalDuration += p.Duration;
        if (totalDuration <= 0 || totalDuration > 120)
            return Results.BadRequest(new { error = $"走行時間（{totalDuration:F1}秒）は 0〜120 秒にしてください。" });

        int samplingFreq = Math.Clamp(req.SamplingFrequency <= 0 ? 96000 : req.SamplingFrequency, 44100, 192000);
        var genParam = new GenerateCommon.GenerationParameter(baseFreq.GetCompiled(), vvvf, train);

        switch (req.Mode?.ToLowerInvariant())
        {
            case "vvvf_line":
                VvvfSimulator.Generation.Audio.VvvfSound.Audio.ExportWavLine(genParam, samplingFreq, false, outPath);
                break;
            case "vvvf_phase_current":
                VvvfSimulator.Generation.Audio.VvvfSound.Audio.ExportWavPhaseCurrent(genParam, samplingFreq, false, outPath);
                break;
            default:
                VvvfSimulator.Generation.Audio.TrainSound.Audio.ExportWavFile(genParam, samplingFreq, false, outPath);
                break;
        }

        if (!File.Exists(outPath)) return Results.Problem("WAV生成に失敗しました。");
        byte[] wavBytes = await File.ReadAllBytesAsync(outPath);
        return Results.File(wavBytes, "audio/wav", $"vvvf_{req.Mode ?? "train"}.wav");
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        if (File.Exists(outPath)) try { File.Delete(outPath); } catch { }
        genLock.Release();
    }
});

// リアルタイム運転用 WebSocket
app.Map("/ws/realtime", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }

    int sampleRate = int.TryParse(context.Request.Query["sampleRate"], out var sr) ? Math.Clamp(sr, 22050, 96000) : 48000;
    RealTimeMode mode = ParseMode(context.Request.Query["mode"]);
    bool useFilter = !string.Equals(context.Request.Query["useFilter"], "false", StringComparison.OrdinalIgnoreCase);

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    using var engine = new RealTimeEngine(sampleRate, SamplePresets.CreateSampleVvvf(), SamplePresets.CreateSampleTrainAudio(), mode, useFilter);
    using var cts = new CancellationTokenSource();
    using var sendLock = new SemaphoreSlim(1, 1);

    async Task SendJsonAsync(object obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        await sendLock.WaitAsync(cts.Token);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
        }
        finally { sendLock.Release(); }
    }

    var sendTask = Task.Run(async () =>
    {
        const int chunkSamples = 1024;
        double chunkSec = (double)chunkSamples / sampleRate;
        var clock = Stopwatch.StartNew();
        double simulatedSec = 0;

        try
        {
            while (!cts.Token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                byte[] packet = engine.GenerateChunkPacket(chunkSamples, 256);

                await sendLock.WaitAsync(cts.Token);
                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.SendAsync(packet, WebSocketMessageType.Binary, true, cts.Token);
                }
                finally { sendLock.Release(); }

                simulatedSec += chunkSec;
                double aheadSec = simulatedSec - clock.Elapsed.TotalSeconds;
                if (aheadSec > 0.08)
                {
                    await Task.Delay(TimeSpan.FromSeconds(aheadSec - 0.04), cts.Token);
                }
                else if (aheadSec < -0.25)
                {
                    // 負荷で遅延が溜まった場合は現在時刻へ同期し直す
                    simulatedSec = clock.Elapsed.TotalSeconds;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }, cts.Token);

    var recvBuf = new byte[16384];
    try
    {
        while (ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                ms.Write(recvBuf, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Text) continue;

            try
            {
                using var doc = JsonDocument.Parse(ms.ToArray());
                var root = doc.RootElement;
                string? type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

                if (type == "notch")
                {
                    int notch = root.GetProperty("notch").GetInt32();
                    double scale = root.TryGetProperty("accelScale", out var sc) ? sc.GetDouble() : 1.0;
                    engine.SetNotch(notch, scale);
                }
                else if (type == "mode")
                {
                    RealTimeMode? m = root.TryGetProperty("mode", out var mp) ? ParseMode(mp.GetString()) : null;
                    bool? uf = root.TryGetProperty("useFilter", out var ufp) ? ufp.GetBoolean() : null;
                    engine.UpdateSettings(mode: m, useFilter: uf);
                }
                else if (type == "config")
                {
                    var deserializer = new Deserializer();
                    VvvfSimulator.Data.Vvvf.Struct? vvvf = null;
                    VvvfSimulator.Data.TrainAudio.Struct? train = null;

                    if (root.TryGetProperty("vvvfYaml", out var vy) && !string.IsNullOrWhiteSpace(vy.GetString()))
                        vvvf = deserializer.Deserialize<VvvfSimulator.Data.Vvvf.Struct>(new StringReader(vy.GetString()!));
                    if (root.TryGetProperty("trainYaml", out var ty) && !string.IsNullOrWhiteSpace(ty.GetString()))
                        train = deserializer.Deserialize<VvvfSimulator.Data.TrainAudio.Struct>(new StringReader(ty.GetString()!));

                    engine.UpdateSettings(vvvfData: vvvf, trainData: train);
                    await SendJsonAsync(new { type = "info", message = "YAML設定を運転台に反映しました" });
                }
                else if (type == "reset")
                {
                    engine.ResetState();
                }
            }
            catch (Exception ex)
            {
                await SendJsonAsync(new { type = "error", message = $"設定エラー: {ex.Message}" });
            }
        }
    }
    catch { }
    finally
    {
        cts.Cancel();
        try { await sendTask; } catch { }
        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
        {
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        }
    }
});

var port = Environment.GetEnvironmentVariable("PORT") ?? "10000";
app.Run($"http://0.0.0.0:{port}");

static RealTimeMode ParseMode(string? m) => m?.ToLowerInvariant() switch
{
    "vvvf_line" => RealTimeMode.VvvfLine,
    "vvvf_phase_current" => RealTimeMode.VvvfPhaseCurrent,
    _ => RealTimeMode.TrainSound
};

public record GenerateRequest(string? Mode, int SamplingFrequency, string? VvvfYaml, string? BaseFreqYaml, string? TrainYaml);

public static class SamplePresets
{
    public static VvvfSimulator.Data.Vvvf.Struct CreateSampleVvvf()
    {
        List<PulseControl> CreateStandardPattern() =>
        [
            new PulseControl
            {
                ControlFrequencyFrom = 0,
                PulseMode = new Pulse { PulseType = PulseTypeName.ASYNC, PulseCount = 1, BaseWave = BaseWaveType.Sine },
                Amplitude = new AmplitudeValue { Default = new AmplitudeValue.Parameter { Mode = AmplitudeValue.Parameter.ValueMode.Linear, StartFrequency = 0, StartAmplitude = 0.05, EndFrequency = 20, EndAmplitude = 0.50, MaxAmplitude = 1.0, CutOffAmplitude = 0 } },
                AsyncModulationData = new AsyncControl
                {
                    CarrierWaveData = new AsyncControl.CarrierFrequency { Mode = AsyncControl.CarrierFrequency.ValueMode.Const, Constant = 1000 },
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
                PulseMode = new Pulse { PulseType = PulseTypeName.ASYNC, PulseCount = 1, BaseWave = BaseWaveType.Sine },
                Amplitude = new AmplitudeValue { Default = new AmplitudeValue.Parameter { Mode = AmplitudeValue.Parameter.ValueMode.Linear, StartFrequency = 20, StartAmplitude = 0.50, EndFrequency = 40, EndAmplitude = 0.85, MaxAmplitude = 1.0, CutOffAmplitude = 0 } },
                AsyncModulationData = new AsyncControl
                {
                    CarrierWaveData = new AsyncControl.CarrierFrequency
                    {
                        Mode = AsyncControl.CarrierFrequency.ValueMode.Moving,
                        MovingValue = new FunctionValue { Type = FunctionValue.FunctionType.Proportional, Start = 20, StartValue = 1000, End = 40, EndValue = 2200 }
                    }
                }
            },
            new PulseControl
            {
                ControlFrequencyFrom = 40,
                PulseMode = new Pulse { PulseType = PulseTypeName.SYNC, PulseCount = 3, Alternative = PulseAlternative.Default, BaseWave = BaseWaveType.Sine },
                Amplitude = new AmplitudeValue { Default = new AmplitudeValue.Parameter { Mode = AmplitudeValue.Parameter.ValueMode.Linear, StartFrequency = 40, StartAmplitude = 0.85, EndFrequency = 50, EndAmplitude = 1.0, MaxAmplitude = 1.0, CutOffAmplitude = 0 } }
            },
            new PulseControl
            {
                ControlFrequencyFrom = 50,
                PulseMode = new Pulse { PulseType = PulseTypeName.SYNC, PulseCount = 1, Alternative = PulseAlternative.Default, BaseWave = BaseWaveType.Sine },
                Amplitude = new AmplitudeValue { Default = new AmplitudeValue.Parameter { Mode = AmplitudeValue.Parameter.ValueMode.Linear, StartFrequency = 50, StartAmplitude = 1.0, EndFrequency = 70, EndAmplitude = 1.0, MaxAmplitude = 1.0, CutOffAmplitude = 0 } }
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
