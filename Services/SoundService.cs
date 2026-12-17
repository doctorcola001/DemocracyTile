using System.IO;
using System.Runtime.InteropServices;

namespace DemocracyCT.Services;

/// <summary>
/// 基于 Windows 原生 winmm (waveOut) 的低延迟多声道内存混音音频引擎 + 原创物理建模 DSP 合成器：
/// - 启动时预烘焙 44.1kHz 无损内存 PCM；
/// - 持久音频流 + ~11ms 环形缓冲，零打开延迟，支持高速连按多音轨实时叠加不吞音；
/// - 若同目录 Sounds/ 下放入自定义 16-bit WAV（ctrl_open.wav / step.wav / deploy.wav / error.wav），自动优先加载。
/// </summary>
public sealed class SoundService : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2; // 立体声 48kHz 16-bit 为 Windows 声卡最原生无损格式
    private const int BitsPerSample = 16;
    private const int BufferFrames = 1024; // ~21.3ms，兼顾极低延迟与零欠载
    private const int BufferCount = 3;

    private const int WAVE_MAPPER = -1;
    private const int CALLBACK_EVENT = 0x00050000;
    private const uint WHDR_DONE = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr hWaveOut, int uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hWaveOut);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hWaveOut);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private sealed class ActiveVoice
    {
        public float[] Samples;
        public int Position;
        public float Gain;

        public ActiveVoice(float[] samples, float gain)
        {
            Samples = samples;
            Gain = gain;
        }
    }

    /// <summary>
    /// 轻量二阶 Biquad 滤波器，用于塑造机械按键的低频厚重壳体与清脆弹片瞬态。
    /// </summary>
    private sealed class BiquadFilter
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        private BiquadFilter(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0;
            _b1 = b1 / a0;
            _b2 = b2 / a0;
            _a1 = a1 / a0;
            _a2 = a2 / a0;
        }

        public static BiquadFilter LowPass(double freq, double q)
        {
            double w0 = 2.0 * Math.PI * freq / SampleRate;
            double cosW = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            return new BiquadFilter(
                (1.0 - cosW) / 2.0, 1.0 - cosW, (1.0 - cosW) / 2.0,
                1.0 + alpha, -2.0 * cosW, 1.0 - alpha);
        }

        public static BiquadFilter BandPass(double freq, double q)
        {
            double w0 = 2.0 * Math.PI * freq / SampleRate;
            double cosW = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            return new BiquadFilter(
                alpha, 0.0, -alpha,
                1.0 + alpha, -2.0 * cosW, 1.0 - alpha);
        }

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1;
            _x1 = x;
            _y2 = _y1;
            _y1 = y;
            return y;
        }
    }

    private readonly object _voiceLock = new();
    private readonly List<ActiveVoice> _voices = new();
    private readonly float[] _ctrlOpenClip;
    private readonly float[][] _stepClips;
    private readonly float[] _errorClip;
    private readonly float[] _deployClip;
    private readonly float[] _laserClip;
    private readonly float[] _dockClip;
    private int _stepCursor;

    private IntPtr _hWaveOut;
    private AutoResetEvent? _waveEvent;
    private Thread? _mixThread;
    private volatile bool _running;
    private bool _disposed;

    public bool IsEnabled { get; set; } = true;

    public SoundService()
    {
        string soundsDir = Path.Combine(AppContext.BaseDirectory, "Sounds");

        _ctrlOpenClip = TryLoadWav(Path.Combine(soundsDir, "ctrl_open.wav"))
                        ?? BakeHeavyCtrlLatch();

        var loadedSteps = new List<float[]>();
        foreach (string candidate in new[] { "step_1.wav", "step_2.wav", "step_3.wav", "step.wav" })
        {
            var clip = TryLoadWav(Path.Combine(soundsDir, candidate));
            if (clip != null) loadedSteps.Add(clip);
        }

        if (loadedSteps.Count > 0)
        {
            _stepClips = loadedSteps.ToArray();
        }
        else
        {
            // 生成 4 组带有细微物理离散差异的重型机械按键声，连按更自然
            _stepClips = new float[4][];
            for (int i = 0; i < _stepClips.Length; i++)
            {
                _stepClips[i] = BakeHeavyMechanicalKey(i);
            }
        }

        _errorClip = TryLoadWav(Path.Combine(soundsDir, "error.wav"))
                     ?? BakeErrorBuzz();
        _deployClip = TryLoadWav(Path.Combine(soundsDir, "deploy.wav"))
                      ?? BakeElectronicDevicePowerUp();
        _laserClip = TryLoadWav(Path.Combine(soundsDir, "laser.wav"))
                     ?? _deployClip;
        _dockClip = BakeDockLatch();

        StartAudioEngine();
    }

    public void PlayCtrlOpen()
    {
        if (!IsEnabled || !_running) return;
        EnqueueVoice(_ctrlOpenClip, 0.86f);
    }

    public void PlayStep(int stepIndex)
    {
        if (!IsEnabled || !_running) return;
        int idx = (_stepCursor++) % _stepClips.Length;
        EnqueueVoice(_stepClips[idx], 0.92f);
    }

    /// <summary>
    /// 战备冷却剩余 3/2/1 秒提示音：削减音量的机械按键声。
    /// </summary>
    public void PlayCooldownTick()
    {
        if (!IsEnabled || !_running) return;
        EnqueueVoice(_stepClips[0], 0.30f);
    }

    public void PlayError()
    {
        if (!IsEnabled || !_running) return;
        EnqueueVoice(_errorClip, 0.78f);
    }

    public void PlayDeploy()
    {
        if (!IsEnabled || !_running) return;
        EnqueueVoice(_deployClip, 0.92f);
    }

    public void PlayLaser()
    {
        if (!IsEnabled || !_running) return;
        EnqueueVoice(_laserClip, 0.95f);
    }

    public void PlayDock()
    {
        if (!IsEnabled || !_running) return;
        EnqueueVoice(_dockClip, 0.70f);
    }

    private void EnqueueVoice(float[] samples, float gain)
    {
        lock (_voiceLock)
        {
            if (_voices.Count >= 16)
            {
                _voices.RemoveAt(0);
            }
            _voices.Add(new ActiveVoice(samples, gain));
        }
    }

    private void StartAudioEngine()
    {
        try
        {
            _waveEvent = new AutoResetEvent(false);
            var format = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
                nAvgBytesPerSec = (uint)(SampleRate * Channels * (BitsPerSample / 8)),
                cbSize = 0
            };

            int res = waveOutOpen(
                out _hWaveOut,
                WAVE_MAPPER,
                ref format,
                _waveEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CALLBACK_EVENT);

            if (res != 0 || _hWaveOut == IntPtr.Zero)
            {
                return;
            }

            _running = true;
            _mixThread = new Thread(MixLoop)
            {
                IsBackground = true,
                Name = "DemocracyCT.AudioMixer",
                Priority = ThreadPriority.Highest
            };
            _mixThread.Start();
        }
        catch
        {
            _running = false;
        }
    }

    private void MixLoop()
    {
        timeBeginPeriod(1);
        int headerSize = Marshal.SizeOf<WAVEHDR>();
        int sampleCountPerBuffer = BufferFrames * Channels;
        int byteLen = sampleCountPerBuffer * sizeof(short);

        var pcmBuffers = new short[BufferCount][];
        var pcmPins = new GCHandle[BufferCount];
        var hdrPtrs = new IntPtr[BufferCount];

        try
        {
            for (int i = 0; i < BufferCount; i++)
            {
                pcmBuffers[i] = new short[sampleCountPerBuffer];
                pcmPins[i] = GCHandle.Alloc(pcmBuffers[i], GCHandleType.Pinned);

                hdrPtrs[i] = Marshal.AllocHGlobal(headerSize);
                var hdr = new WAVEHDR
                {
                    lpData = pcmPins[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)byteLen,
                    dwFlags = 0
                };
                Marshal.StructureToPtr(hdr, hdrPtrs[i], false);
                waveOutPrepareHeader(_hWaveOut, hdrPtrs[i], headerSize);

                FillBuffer(pcmBuffers[i]);
                waveOutWrite(_hWaveOut, hdrPtrs[i], headerSize);
            }

            while (_running)
            {
                _waveEvent?.WaitOne(10);
                if (!_running) break;

                for (int i = 0; i < BufferCount; i++)
                {
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtrs[i]);
                    if ((hdr.dwFlags & WHDR_DONE) != 0)
                    {
                        FillBuffer(pcmBuffers[i]);
                        waveOutWrite(_hWaveOut, hdrPtrs[i], headerSize);
                    }
                }
            }
        }
        finally
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                waveOutReset(_hWaveOut);
            }

            for (int i = 0; i < BufferCount; i++)
            {
                if (hdrPtrs[i] != IntPtr.Zero)
                {
                    if (_hWaveOut != IntPtr.Zero)
                    {
                        waveOutUnprepareHeader(_hWaveOut, hdrPtrs[i], headerSize);
                    }
                    Marshal.FreeHGlobal(hdrPtrs[i]);
                }

                if (pcmPins[i].IsAllocated)
                {
                    pcmPins[i].Free();
                }
            }

            timeEndPeriod(1);
        }
    }

    private void FillBuffer(short[] output)
    {
        Array.Clear(output, 0, output.Length);

        lock (_voiceLock)
        {
            if (_voices.Count == 0)
            {
                return;
            }

            for (int frameIdx = 0; frameIdx < BufferFrames; frameIdx++)
            {
                float mix = 0f;

                for (int v = _voices.Count - 1; v >= 0; v--)
                {
                    var voice = _voices[v];
                    if (voice.Position < voice.Samples.Length)
                    {
                        mix += voice.Samples[voice.Position++] * voice.Gain;
                    }
                    else
                    {
                        _voices.RemoveAt(v);
                    }
                }

                // 单声道未过载时保持 100% 原始无损波形，仅在多音轨叠加超过 0.92 时柔和限幅
                float sample;
                if (mix > 0.92f)
                {
                    sample = 0.92f + 0.08f * MathF.Tanh((mix - 0.92f) * 4f);
                }
                else if (mix < -0.92f)
                {
                    sample = -0.92f + 0.08f * MathF.Tanh((mix + 0.92f) * 4f);
                }
                else
                {
                    sample = mix;
                }

                short pcm = (short)Math.Clamp(sample * 32767f, short.MinValue, short.MaxValue);
                int outPos = frameIdx * Channels;
                output[outPos] = pcm;
                output[outPos + 1] = pcm;
            }
        }
    }

    #region 原创高清物理建模 DSP 合成器

    /// <summary>
    /// 按住 Ctrl 展开战术腕表/面板声：低沉厚实的机械锁扣解锁 + 短促金属滑轨卡入到位（~175ms）。
    /// </summary>
    private static float[] BakeHeavyCtrlLatch()
    {
        int totalSamples = (int)(SampleRate * 0.175);
        var data = new float[totalSamples];
        var rng = new Random(4096);

        var lpBody = BiquadFilter.LowPass(240.0, 0.9);
        var bpMetal = BiquadFilter.BandPass(1650.0, 2.2);
        var bpLatch = BiquadFilter.BandPass(2450.0, 3.0);

        double phaseSub = 0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            double noise = rng.NextDouble() * 2.0 - 1.0;

            // 1. 0~45ms：机械锁扣低频松脱“咔”
            double subFreq = 135.0 * Math.Exp(-t * 28.0) + 62.0;
            phaseSub += 2.0 * Math.PI * subFreq / SampleRate;
            double unlockEnv = Math.Min(1.0, t / 0.002) * Math.Exp(-t * 36.0);
            double unlockBody = (Math.Sin(phaseSub) * 0.72 + lpBody.Process(noise) * 0.55) * unlockEnv;

            // 2. 15~95ms：短促金属滑轨摩擦展开
            double slide = 0.0;
            if (t >= 0.015 && t < 0.105)
            {
                double st = t - 0.015;
                double sEnv = Math.Sin(Math.PI * st / 0.090);
                slide = bpMetal.Process(noise) * sEnv * 0.28;
            }

            // 3. 88~165ms：面板到位锁止“哒”
            double lockClick = 0.0;
            if (t >= 0.088)
            {
                double lt = t - 0.088;
                double lEnv = Math.Min(1.0, lt / 0.0018) * Math.Exp(-lt * 65.0);
                double lSub = Math.Sin(2.0 * Math.PI * (95.0 + 75.0 * Math.Exp(-lt * 80.0)) * lt);
                lockClick = (lSub * 0.65 + bpLatch.Process(noise) * 0.45) * lEnv;
            }

            double mix = unlockBody * 0.65 + slide + lockClick * 0.72;
            data[i] = (float)Math.Tanh(mix * 1.15);
        }

        return NormalizePeak(data, 0.84f);
    }

    /// <summary>
    /// 重型军工物理按钮敲击声（偏向中低音、沉重扎实、绝不尖细）：
    /// - 主体为 75~175Hz 壳体下压低频撞击共鸣（模拟重型物理键帽触底的厚重“咚/哒”感）；
    /// - 辅以极短 3ms 机械微动弹片触点（仅提供清晰按压确认感，不刺耳）；
    /// - 极轻 16ms 阻尼回弹尾韵。
    /// </summary>
    private static float[] BakeHeavyMechanicalKey(int variant)
    {
        int totalSamples = (int)(SampleRate * 0.072); // 72ms 干脆厚实，高速连搓绝不糊
        var data = new float[totalSamples];
        var rng = new Random(7701 + variant * 113);

        // 4 组变体做极其细微的物理离散微调（±3.5%），消除机械感呆板
        double pitchJitter = 1.0 + (variant - 1.5) * 0.025;

        var lpThump = BiquadFilter.LowPass(260.0, 1.1);
        var bpMid = BiquadFilter.BandPass(540.0 * pitchJitter, 1.8);
        var bpSwitch = BiquadFilter.BandPass(2200.0 * pitchJitter, 2.4);

        double phaseThump = 0;
        double phaseShell = 0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            double noise = rng.NextDouble() * 2.0 - 1.0;

            // 1. 核心厚重低频下压撞击（175Hz -> 68Hz 迅速下潜，提供沉甸甸的军工物理手感）
            double thumpFreq = (108.0 * Math.Exp(-t * 140.0) + 68.0) * pitchJitter;
            phaseThump += 2.0 * Math.PI * thumpFreq / SampleRate;
            double thumpEnv = Math.Min(1.0, t / 0.0012) * Math.Exp(-t * 62.0);
            double thump = (Math.Sin(phaseThump) * 0.82 + lpThump.Process(noise) * 0.55) * thumpEnv;

            // 2. 键帽塑料/金属壳体中低频实体共鸣（260Hz 附近短共鸣，不发闷但依然偏低音）
            double shellFreq = 255.0 * pitchJitter;
            phaseShell += 2.0 * Math.PI * shellFreq / SampleRate;
            double shellEnv = Math.Min(1.0, t / 0.0010) * Math.Exp(-t * 115.0);
            double shell = (Math.Sin(phaseShell) * 0.35 + bpMid.Process(noise) * 0.50) * shellEnv;

            // 3. 极短机械开关触点（前 4.5ms，点到为止，干净清脆而不尖细）
            double tactile = 0.0;
            if (t < 0.008)
            {
                double swEnv = Math.Min(1.0, t / 0.0006) * Math.Exp(-t * 480.0);
                tactile = bpSwitch.Process(noise) * swEnv * 0.42;
            }

            // 4. 轻微阻尼回弹感（第 18ms 处的微小次级撞击）
            double rebound = 0.0;
            if (t >= 0.018 && t < 0.042)
            {
                double rt = t - 0.018;
                double rEnv = Math.Min(1.0, rt / 0.0015) * Math.Exp(-rt * 150.0);
                rebound = Math.Sin(2.0 * Math.PI * 130.0 * pitchJitter * rt) * rEnv * 0.22;
            }

            double sample = thump * 0.95 + shell * 0.42 + tactile + rebound;
            data[i] = (float)Math.Tanh(sample * 1.25);
        }

        return NormalizePeak(data, 0.90f);
    }

    /// <summary>
    /// 终端指令拒绝音：低沉有力的双段工业蜂鸣。
    /// </summary>
    private static float[] BakeErrorBuzz()
    {
        int totalSamples = (int)(SampleRate * 0.20);
        var data = new float[totalSamples];
        var lp = BiquadFilter.LowPass(900.0, 0.9);

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            bool inFirst = t < 0.075;
            bool inSecond = t >= 0.095 && t < 0.190;
            if (!inFirst && !inSecond) continue;

            double localT = inFirst ? t : t - 0.095;
            double dur = inFirst ? 0.075 : 0.095;
            double f1 = inFirst ? 168.0 : 132.0;
            double f2 = f1 * 1.07;

            double env = Math.Min(1.0, localT / 0.003) * Math.Min(1.0, (dur - localT) / 0.018);
            double raw = Math.Tanh((Math.Sin(2 * Math.PI * f1 * localT) + Math.Sin(2 * Math.PI * f2 * localT)) * 1.8);
            data[i] = (float)(lp.Process(raw) * env * 0.65);
        }

        return NormalizePeak(data, 0.78f);
    }

    /// <summary>
    /// 搓球成功：原创高清电子设备通电启动长音（~920ms）。
    /// - 开头：一记厚重机械确认落锁；
    /// - 机身低频核心：112Hz + 150Hz 温暖稳定的电子设备通电嗡鸣；
    /// - 主启动长音：柔和顺滑从 460Hz 充能爬升至 988Hz (B5) 并稳定长鸣，带细微 24Hz 电子核心脉冲与干净余韵衰减。
    /// </summary>
    private static float[] BakeElectronicDevicePowerUp()
    {
        double duration = 0.92;
        int totalSamples = (int)(SampleRate * duration);
        var data = new float[totalSamples];
        var rng = new Random(9001);

        var lpWarm = BiquadFilter.LowPass(2600.0, 0.8);
        var bpLock = BiquadFilter.BandPass(1800.0, 2.0);

        double phaseCore1 = 0;
        double phaseCore2 = 0;
        double phaseLead = 0;
        double phaseHarm = 0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            double noise = rng.NextDouble() * 2.0 - 1.0;

            // 1. 0~35ms：最后一下重型确认机械按键到位
            double latch = 0.0;
            if (t < 0.045)
            {
                double lEnv = Math.Min(1.0, t / 0.0015) * Math.Exp(-t * 85.0);
                double lBody = Math.Sin(2.0 * Math.PI * (150.0 * Math.Exp(-t * 110.0) + 72.0) * t);
                latch = (lBody * 0.75 + bpLock.Process(noise) * 0.25) * lEnv * 0.65;
            }

            // 2. 电子设备低频核心通电嗡鸣（112Hz + 150Hz 纯四度，提供沉稳机身通电感）
            double coreRamp = 1.0 - Math.Exp(-t * 12.0);
            double coreF1 = 86.0 + 26.0 * coreRamp;  // -> 112Hz
            double coreF2 = 115.0 + 35.0 * coreRamp; // -> 150Hz
            phaseCore1 += 2.0 * Math.PI * coreF1 / SampleRate;
            phaseCore2 += 2.0 * Math.PI * coreF2 / SampleRate;

            double coreAttack = Math.Min(1.0, t / 0.035);
            double coreDecay = t < 0.42 ? 1.0 : Math.Exp(-(t - 0.42) * 3.8);
            double coreHum = (Math.Sin(phaseCore1) * 0.58 + Math.Sin(phaseCore2) * 0.36) * coreAttack * coreDecay * 0.48;

            // 3. 标志性电子设备启动长音（440Hz -> 987.77Hz 顺滑充能上扬后稳定长鸣）
            double leadRamp = 1.0 - Math.Exp(-t * 9.5);
            double leadFreq = 440.0 + (987.77 - 440.0) * leadRamp;
            phaseLead += 2.0 * Math.PI * leadFreq / SampleRate;
            phaseHarm += 2.0 * Math.PI * (leadFreq * 1.4983) / SampleRate; // 柔和五度泛音

            double leadAttack = Math.Min(1.0, Math.Max(0.0, (t - 0.018) / 0.055));
            double leadSustain = t < 0.46 ? 1.0 : Math.Exp(-(t - 0.46) * 4.4);
            double tailFade = t > duration - 0.08 ? Math.Max(0.0, (duration - t) / 0.08) : 1.0;

            // 24Hz 细微电子旋转脉冲，贴近手持设备充能激活的律动
            double pulse = 0.91 + 0.09 * Math.Sin(2.0 * Math.PI * 24.0 * t);

            double leadRaw = (Math.Sin(phaseLead) * 0.62 + Math.Sin(phaseHarm) * 0.24) * pulse;
            double leadTone = lpWarm.Process(leadRaw) * leadAttack * leadSustain * tailFade * 0.56;

            data[i] = (float)Math.Tanh((latch + coreHum + leadTone) * 1.15);
        }

        return NormalizePeak(data, 0.88f);
    }

    private static float[] BakeDockLatch()
    {
        int totalSamples = (int)(SampleRate * 0.095);
        var data = new float[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            double freq = t < 0.04 ? 220.0 : 330.0;
            double lt = t < 0.04 ? t : t - 0.04;
            double env = Math.Min(1.0, lt / 0.002) * Math.Exp(-lt * 45.0);
            data[i] = (float)(Math.Sin(2 * Math.PI * freq * t) * env * 0.55);
        }
        return NormalizePeak(data, 0.65f);
    }

    private static float[] NormalizePeak(float[] data, float targetPeak)
    {
        float max = 0f;
        for (int i = 0; i < data.Length; i++)
        {
            float a = MathF.Abs(data[i]);
            if (a > max) max = a;
        }
        if (max > 1e-6f)
        {
            float scale = targetPeak / max;
            for (int i = 0; i < data.Length; i++)
            {
                data[i] *= scale;
            }
        }
        return data;
    }

    #endregion

    private static float[]? TryLoadWav(string path)
    {
        if (!File.Exists(path)) return null;

        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);

            if (new string(br.ReadChars(4)) != "RIFF") return null;
            br.ReadInt32();
            if (new string(br.ReadChars(4)) != "WAVE") return null;

            short audioFormat = 0;
            short channels = 0;
            int sampleRate = 0;
            short bitsPerSample = 0;
            byte[]? pcmBytes = null;

            while (fs.Position + 8 <= fs.Length)
            {
                string chunkId = new string(br.ReadChars(4));
                int chunkSize = br.ReadInt32();
                long nextChunk = fs.Position + chunkSize + (chunkSize % 2);

                if (chunkId == "fmt ")
                {
                    audioFormat = br.ReadInt16();
                    channels = br.ReadInt16();
                    sampleRate = br.ReadInt32();
                    br.ReadInt32();
                    br.ReadInt16();
                    bitsPerSample = br.ReadInt16();
                }
                else if (chunkId == "data")
                {
                    pcmBytes = br.ReadBytes(chunkSize);
                    break;
                }

                fs.Position = Math.Min(nextChunk, fs.Length);
            }

            if (pcmBytes == null || audioFormat != 1 || bitsPerSample != 16 || channels < 1 || sampleRate <= 0)
            {
                return null;
            }

            int frameCount = pcmBytes.Length / (2 * channels);
            var mono = new float[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                {
                    short s = BitConverter.ToInt16(pcmBytes, (i * channels + c) * 2);
                    sum += s / 32768f;
                }
                mono[i] = sum / channels;
            }

            if (sampleRate == SampleRate)
            {
                return mono;
            }

            int outLen = (int)Math.Round((double)mono.Length * SampleRate / sampleRate);
            var resampled = new float[outLen];
            double ratio = (double)(mono.Length - 1) / Math.Max(1, outLen - 1);
            for (int i = 0; i < outLen; i++)
            {
                double srcPos = i * ratio;
                int i0 = (int)srcPos;
                int i1 = Math.Min(i0 + 1, mono.Length - 1);
                float frac = (float)(srcPos - i0);
                resampled[i] = mono[i0] * (1f - frac) + mono[i1] * frac;
            }
            return resampled;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _waveEvent?.Set();
        _mixThread?.Join(300);

        if (_hWaveOut != IntPtr.Zero)
        {
            waveOutClose(_hWaveOut);
            _hWaveOut = IntPtr.Zero;
        }

        _waveEvent?.Dispose();
    }
}
