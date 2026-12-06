using NAudio.Wave;
using System;
using System.Diagnostics;
using System.Threading;
using VvvfSimulator.Data.Vvvf;
using VvvfSimulator.Vvvf.Calculation;
using static VvvfSimulator.Data.Vvvf.Struct.PulseControl.Pulse;
using static VvvfSimulator.Generation.Audio.TrainSound.Audio;
using static VvvfSimulator.Generation.Audio.TrainSound.AudioFilter;
using static VvvfSimulator.Vvvf.Model.Struct;

namespace VvvfSimulator.Web
{
    public enum RealTimeMode
    {
        TrainSound,
        VvvfLine,
        VvvfPhaseCurrent
    }

    public sealed class RealTimeEngine : IDisposable
    {
        private sealed class DirectSampleProvider(int sampleRate) : ISampleProvider
        {
            private float[] _src = [];
            private int _pos;
            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);

            public void SetInput(float[] buffer)
            {
                _src = buffer;
                _pos = 0;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int n = Math.Min(count, _src.Length - _pos);
                if (n > 0)
                {
                    Array.Copy(_src, _pos, buffer, offset, n);
                    _pos += n;
                }
                return n;
            }
        }

        private readonly object _lock = new();
        private readonly int _sampleRate;
        private readonly DirectSampleProvider _source;
        private ISampleProvider _filterChain;
        private CppConvolutionFilter? _convFilter;

        private Data.Vvvf.Struct _vvvfData;
        private Data.TrainAudio.Struct _trainData;
        private Domain _control;

        // 運転台操作パラメータ
        private volatile int _notch = 0; // -5(EB) .. -1(B1), 0(N), +1(P1) .. +4(P4)
        private double _accelRateHzPerSec = 0;
        private bool _isBraking = false;
        private bool _isFreeRunning = true;
        private double _maxFrequencyHz = 130.0;
        private bool _useFilter = true;
        private RealTimeMode _mode = RealTimeMode.TrainSound;

        public RealTimeEngine(
            int sampleRate,
            Data.Vvvf.Struct vvvfData,
            Data.TrainAudio.Struct trainData,
            RealTimeMode mode,
            bool useFilter)
        {
            _sampleRate = Math.Clamp(sampleRate, 22050, 96000);
            _vvvfData = vvvfData;
            _trainData = trainData;
            _mode = mode;
            _useFilter = useFilter;
            _control = new Domain(_trainData.MotorSpec);
            _control.SetPowerOff(true);
            _control.SetFreeRun(true);

            _source = new DirectSampleProvider(_sampleRate);
            _filterChain = _source;
            RebuildFilterChain();
        }

        private void RebuildFilterChain()
        {
            _convFilter?.Dispose();
            _convFilter = null;

            ISampleProvider chain = _source;
            if (_useFilter)
            {
                if (_trainData.UseFilters && _trainData.Filters.Count > 0)
                {
                    chain = new MonauralFilter(chain, _trainData.GetFilteres(_sampleRate));
                }
                if (_trainData.UseConvolutionFilter && _trainData.ImpulseResponse.Length > 0)
                {
                    _convFilter = new CppConvolutionFilter(chain, 1024, _trainData.GetImpulseResponse(_sampleRate));
                    chain = _convFilter;
                }
            }
            _filterChain = chain;
        }

        public void SetNotch(int notch, double accelScale = 1.0)
        {
            lock (_lock)
            {
                _notch = Math.Clamp(notch, -5, 4);
                accelScale = Math.Clamp(accelScale, 0.2, 3.0);

                if (_notch > 0)
                {
                    _isBraking = false;
                    _isFreeRunning = false;
                    _accelRateHzPerSec = _notch switch
                    {
                        1 => 2.0,
                        2 => 4.0,
                        3 => 6.0,
                        _ => 8.5,
                    } * accelScale;
                }
                else if (_notch < 0)
                {
                    _isBraking = true;
                    _isFreeRunning = false;
                    _accelRateHzPerSec = _notch switch
                    {
                        -1 => -2.0,
                        -2 => -4.0,
                        -3 => -6.0,
                        -4 => -8.5,
                        _ => -12.0,
                    } * accelScale;
                }
                else
                {
                    _isFreeRunning = true;
                    _accelRateHzPerSec = 0;
                }
            }
        }

        public void UpdateSettings(
            RealTimeMode? mode = null,
            bool? useFilter = null,
            Data.Vvvf.Struct? vvvfData = null,
            Data.TrainAudio.Struct? trainData = null)
        {
            lock (_lock)
            {
                if (mode.HasValue) _mode = mode.Value;

                bool needRebuildFilter = false;
                if (useFilter.HasValue && _useFilter != useFilter.Value)
                {
                    _useFilter = useFilter.Value;
                    needRebuildFilter = true;
                }
                if (vvvfData != null)
                {
                    _vvvfData = vvvfData;
                }
                if (trainData != null)
                {
                    _trainData = trainData;
                    _control.Motor = new VvvfSimulator.Vvvf.Model.Motor(_trainData.MotorSpec);
                    needRebuildFilter = true;
                }

                if (needRebuildFilter)
                {
                    RebuildFilterChain();
                }
            }
        }

        public void ResetState()
        {
            lock (_lock)
            {
                _notch = 0;
                _accelRateHzPerSec = 0;
                _isBraking = false;
                _isFreeRunning = true;
                _control = new Domain(_trainData.MotorSpec);
                _control.SetPowerOff(true);
                _control.SetFreeRun(true);
                _convFilter?.Reset();
            }
        }

        /// <summary>
        /// 1チャンク分の音声と計器・波形データを含むバイナリパケットを生成する
        /// </summary>
        public byte[] GenerateChunkPacket(int sampleCount = 1024, int previewCount = 256)
        {
            var sw = Stopwatch.StartNew();
            previewCount = Math.Min(previewCount, sampleCount);

            float[] rawBuffer = new float[sampleCount];
            float[] filteredBuffer = new float[sampleCount];
            sbyte[] pwmPreview = new sbyte[previewCount];
            int previewStart = sampleCount - previewCount;

            float baseFreq, ctrlFreq, amplitude, carrierFreq;
            byte pulseType, pulseCount, flags, pwmLevel;
            RealTimeMode currentMode;

            lock (_lock)
            {
                currentMode = _mode;
                double dt = 1.0 / _sampleRate;
                double chunkDt = sampleCount * dt;

                // 本家 RealTimeFrequencyControl 相当の制御
                _control.SetBraking(_isBraking);
                _control.SetPowerOff(_isFreeRunning);

                var baseWave = _control.GetBaseWaveInstance();
                double angleFreq = baseWave.AngleFrequency;
                if (!_isFreeRunning)
                {
                    angleFreq += (_accelRateHzPerSec * 2.0 * Math.PI) * chunkDt;
                    double maxAngle = _maxFrequencyHz * 2.0 * Math.PI;
                    if (angleFreq < 0) angleFreq = 0;
                    if (angleFreq > maxAngle) angleFreq = maxAngle;
                }

                if (!_control.IsFreeRun())
                {
                    if (_control.IsBaseWaveTimeChangeAllowed() && angleFreq != 0)
                    {
                        double amp = baseWave.AngleFrequency / angleFreq;
                        baseWave.Time *= amp;
                    }
                    baseWave.AngleFrequency = angleFreq;
                    _control.SetControlFrequency(baseWave.Frequency);
                }

                _control.ProcessControlParameter(chunkDt, _vvvfData.JerkSetting);
                Analyze.Calculate(_control, _vvvfData);

                double motorGain = Math.Pow(10, _trainData.MotorVolumeDb);
                double totalGain = Math.Pow(10, _trainData.TotalVolumeDb);

                for (int i = 0; i < sampleCount; i++)
                {
                    _control.AddTimeAll(dt);
                    PhaseState state = Common.CalculatePhsaseState(_control, 0);

                    if (currentMode == RealTimeMode.TrainSound)
                    {
                        double motorPwmSound = _control.Motor.Parameter.DiffTe * motorGain;
                        double motorSound = CalculateHarmonicSounds(_control, _trainData.HarmonicSound);
                        double gearSound = CalculateHarmonicSounds(_control, _trainData.GearSound);
                        rawBuffer[i] = (float)((motorPwmSound + motorSound + gearSound) * totalGain);
                    }
                    else if (currentMode == RealTimeMode.VvvfLine)
                    {
                        rawBuffer[i] = (float)((state.U - state.V) * 0.35);
                    }
                    else
                    {
                        rawBuffer[i] = (float)((state.U - state.V * 0.5 - state.W * 0.5) * 0.35);
                    }

                    if (i >= previewStart)
                    {
                        pwmPreview[i - previewStart] = (sbyte)(state.U - state.V);
                    }
                }

                if (currentMode == RealTimeMode.TrainSound)
                {
                    _source.SetInput(rawBuffer);
                    _filterChain.Read(filteredBuffer, 0, sampleCount);
                }
                else
                {
                    Array.Copy(rawBuffer, filteredBuffer, sampleCount);
                }

                var es = _control.ElectricalState;
                baseFreq = (float)_control.GetBaseWaveInstance().Frequency;
                ctrlFreq = (float)_control.GetControlFrequency();
                amplitude = (float)(es.BaseWaveAmplitude ?? 0.0);
                pwmLevel = (byte)es.PwmLevel;

                if (es.IsNone || es.PulsePattern == null)
                {
                    pulseType = 255;
                    pulseCount = 0;
                    carrierFreq = 0;
                }
                else
                {
                    pulseType = (byte)es.PulsePattern.PulseMode.PulseType;
                    pulseCount = (byte)Math.Clamp(es.PulsePattern.PulseMode.PulseCount, 0, 255);
                    if (es.CarrierFrequency?.BaseFrequency is ElectricalParameter.CarrierParameter.ConstantFrequency cf)
                        carrierFreq = (float)cf.Value;
                    else if (es.CarrierFrequency?.BaseFrequency is ElectricalParameter.CarrierParameter.VibratoFrequency vf)
                        carrierFreq = (float)((vf.Highest + vf.Lowest) * 0.5);
                    else
                        carrierFreq = 0;
                }

                flags = 0;
                if (_control.IsBraking()) flags |= 1 << 0;
                if (_control.IsFreeRun()) flags |= 1 << 1;
                if (_control.IsPowerOff()) flags |= 1 << 2;
                if (es.IsZeroOutput) flags |= 1 << 3;
                if (es.IsNone) flags |= 1 << 4;
            }

            sw.Stop();
            float cpuMs = (float)sw.Elapsed.TotalMilliseconds;

            // パケット組み立て: Header(32B) + PCM Int16(sampleCount*2B) + PWM Preview(previewCount*1B)
            int totalBytes = 32 + sampleCount * 2 + previewCount;
            byte[] packet = new byte[totalBytes];
            Span<byte> span = packet.AsSpan();

            BitConverter.TryWriteBytes(span[0..4], baseFreq);
            BitConverter.TryWriteBytes(span[4..8], ctrlFreq);
            BitConverter.TryWriteBytes(span[8..12], amplitude);
            BitConverter.TryWriteBytes(span[12..16], carrierFreq);
            packet[16] = pulseType;
            packet[17] = pulseCount;
            packet[18] = flags;
            packet[19] = pwmLevel;
            BitConverter.TryWriteBytes(span[20..24], sampleCount);
            BitConverter.TryWriteBytes(span[24..28], previewCount);
            BitConverter.TryWriteBytes(span[28..32], cpuMs);

            int pcmOffset = 32;
            for (int i = 0; i < sampleCount; i++)
            {
                // ソフトクリッピング付き Int16 変換
                float s = filteredBuffer[i];
                if (s > 1.0f || s < -1.0f) s = MathF.Tanh(s);
                short pcm = (short)Math.Clamp((int)(s * 32767.0f), -32768, 32767);
                BitConverter.TryWriteBytes(span.Slice(pcmOffset + i * 2, 2), pcm);
            }

            int previewOffset = pcmOffset + sampleCount * 2;
            for (int i = 0; i < previewCount; i++)
            {
                packet[previewOffset + i] = (byte)pwmPreview[i];
            }

            return packet;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _convFilter?.Dispose();
                _convFilter = null;
            }
        }
    }
}
