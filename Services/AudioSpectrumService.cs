using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Studio-grade real-time 2048-point FFT spectrum analyzer &amp; spectral-flux beat onset detector
/// using Windows WASAPI Loopback Capture.
/// Features 7 genuinely independent frequency bands (no cloned mirror bars), expansive dynamic range
/// (zero brick-wall compression), instant-attack kick/snare BeatPunch, and zero per-frame heap allocations.
/// </summary>
public sealed class AudioSpectrumService : IDisposable
{
    private const int FftSize = 2048;
    private const int InternalBands = 9;

    // 9 log-spaced musical bands: Sub-bass -> Kick/Bass -> Low-Mid -> Body -> Vocal -> Presence -> Brilliance -> Hi-hat -> Air
    private static readonly double[] BandEdges = { 35, 85, 175, 360, 720, 1450, 2800, 5200, 9000, 14500 };
    private static readonly double[] BandWeights = { 0.92, 1.04, 0.98, 1.05, 1.15, 1.25, 1.32, 1.38, 1.22 };

    private readonly object _bufferLock = new();
    private readonly float[] _ringBuffer = new float[FftSize];
    private readonly float[] _hannWindow = new float[FftSize];
    private readonly double[] _fftReal = new double[FftSize];
    private readonly double[] _fftImag = new double[FftSize];
    private readonly double[] _prevMag = new double[128]; // bins 0..127 (~0..3 kHz) for true spectral-flux beat onset
    private readonly double[] _rawBands = new double[InternalBands];
    private readonly double[] _smoothedBands = new double[InternalBands];
    private readonly double[] _bandSlowAvg = new double[InternalBands];
    private readonly double[] _out5 = new double[5];
    private readonly double[] _out7 = new double[7];
    private readonly double[] _out9 = new double[9];

    private int _ringWritePos;
    private int _sampleRate = 48000;
    private DateTime _lastNonSilentUtc = DateTime.MinValue;
    private double _agcPeak = 0.06;
    private double _kickBaseline = 0.01;
    private double _fluxBaseline = 0.01;
    private double _beatPunch;
    private double _smoothedSubBass;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _captureDevice;
    private string? _activeDeviceId;
    private DateTime _lastDeviceCheckUtc = DateTime.MinValue;
    private readonly object _captureLock = new();
    private volatile bool _captureEnabled = true;
    private bool _disposed;

    public bool IsCaptureEnabled => _captureEnabled;

    /// <summary>
    /// Sleeps the WASAPI loopback capture thread entirely during long silence (0 audio callbacks, 0 CPU),
    /// and wakes it instantly when sound returns.
    /// </summary>
    public void SetCaptureEnabled(bool enabled)
    {
        if (_disposed || enabled == _captureEnabled) return;
        _captureEnabled = enabled;
        if (enabled)
        {
            _lastDeviceCheckUtc = DateTime.MinValue;
            _ = Task.Run(TryStartCapture);
        }
        else
        {
            _ = Task.Run(() => { lock (_captureLock) StopCapture(); });
            Array.Clear(_smoothedBands);
            Array.Clear(_prevMag);
            _beatPunch = 0;
            _smoothedSubBass = 0;
        }
    }

    public bool IsReceivingAudio => (DateTime.UtcNow - _lastNonSilentUtc).TotalMilliseconds < 180;

    /// <summary>
    /// Crisp spectral-flux beat onset intensity (0..1): snaps sharply upward ON real kick/clap/snare hits
    /// and decays cleanly between beats (zero fake continuous hovering).
    /// </summary>
    public double SubBassPunch => _beatPunch;

    /// <summary>
    /// Sustained low-frequency bass level (0..1) for subtle organic energy.
    /// </summary>
    public double BassEnergy => _smoothedSubBass;

    public AudioSpectrumService()
    {
        for (int i = 0; i < FftSize; i++)
        {
            _hannWindow[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1))));
        }
    }

    public void StartAsync()
    {
        if (_disposed) return;
        _ = Task.Run(TryStartCapture);
    }

    public void EnsureDefaultDevice()
    {
        if (_disposed || !_captureEnabled) return;
        if ((DateTime.UtcNow - _lastDeviceCheckUtc).TotalSeconds < 3.0) return;
        _lastDeviceCheckUtc = DateTime.UtcNow;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_capture == null || dev.ID != _activeDeviceId)
            {
                TryStartCapture();
            }
        }
        catch { }
    }

    private void TryStartCapture()
    {
        if (_disposed || !_captureEnabled) return;
        lock (_captureLock)
        {
            if (!_captureEnabled) return;
            TryStartCaptureCore();
        }
    }

    private void TryStartCaptureCore()
    {
        StopCapture();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _activeDeviceId = device.ID;

            var capture = new WasapiLoopbackCapture(device);
            _sampleRate = capture.WaveFormat.SampleRate > 0 ? capture.WaveFormat.SampleRate : 48000;
            capture.DataAvailable += OnAudioDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            capture.StartRecording();
            _captureDevice = device;
            _capture = capture;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Spectrum] Loopback start failed: {ex.Message}");
            _capture = null;
            _captureDevice?.Dispose();
            _captureDevice = null;
            _activeDeviceId = null;
        }
    }

    private void StopCapture()
    {
        var cap = _capture;
        var dev = _captureDevice;
        _capture = null;
        _captureDevice = null;

        if (cap != null)
        {
            try
            {
                cap.DataAvailable -= OnAudioDataAvailable;
                cap.RecordingStopped -= OnRecordingStopped;
                cap.StopRecording();
                cap.Dispose();
            }
            catch { }
        }

        try { dev?.Dispose(); } catch { }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (!_disposed && e.Exception != null)
        {
            _activeDeviceId = null;
        }
    }

    private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_disposed || e.BytesRecorded <= 0 || _capture == null) return;

        var fmt = _capture.WaveFormat;
        int channels = Math.Max(1, fmt.Channels);
        int bytesPerSample = fmt.BitsPerSample / 8;
        if (bytesPerSample <= 0) return;

        int frameBytes = channels * bytesPerSample;
        int frameCount = e.BytesRecorded / frameBytes;
        if (frameCount <= 0) return;

        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat
                       || (fmt.Encoding == WaveFormatEncoding.Extensible && bytesPerSample == 4);
        double maxAbs = 0;

        lock (_bufferLock)
        {
            for (int f = 0; f < frameCount; f++)
            {
                int frameOffset = f * frameBytes;
                float mono = 0f;

                if (isFloat && bytesPerSample == 4)
                {
                    for (int ch = 0; ch < channels; ch++)
                        mono += BitConverter.ToSingle(e.Buffer, frameOffset + ch * 4);
                    mono /= channels;
                }
                else if (bytesPerSample == 2)
                {
                    for (int ch = 0; ch < channels; ch++)
                        mono += BitConverter.ToInt16(e.Buffer, frameOffset + ch * 2) / 32768f;
                    mono /= channels;
                }

                double absVal = Math.Abs(mono);
                if (absVal > maxAbs) maxAbs = absVal;

                _ringBuffer[_ringWritePos] = mono;
                _ringWritePos = (_ringWritePos + 1) % FftSize;
            }
        }

        if (maxAbs > 0.00025)
        {
            _lastNonSilentUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Computes real-time 2048-pt FFT spectrum &amp; spectral-flux beat onset mapped to the chosen style.
    /// Zero per-frame heap allocations.
    /// </summary>
    public double[] SampleSpectrum(float masterVolumeScalar, bool isMuted, string style, double sensitivity = 1.15)
    {
        EnsureDefaultDevice();

        bool silent = isMuted || !IsReceivingAudio;
        if (silent)
        {
            for (int i = 0; i < InternalBands; i++)
            {
                _smoothedBands[i] *= 0.68;
                if (_smoothedBands[i] < 0.004) _smoothedBands[i] = 0;
                _bandSlowAvg[i] *= 0.85;
            }
            _beatPunch *= 0.62;
            if (_beatPunch < 0.004) _beatPunch = 0;
            _smoothedSubBass *= 0.68;
            if (_smoothedSubBass < 0.004) _smoothedSubBass = 0;
            return ProjectToStyle(style);
        }

        float volComp = 1.0f / Math.Clamp(masterVolumeScalar, 0.05f, 1.0f);

        lock (_bufferLock)
        {
            int pos = _ringWritePos;
            for (int i = 0; i < FftSize; i++)
            {
                float sample = _ringBuffer[pos] * volComp;
                _fftReal[i] = sample * _hannWindow[i];
                _fftImag[i] = 0.0;
                pos++;
                if (pos == FftSize) pos = 0;
            }
        }

        ComputeFftInPlace(_fftReal, _fftImag);

        double binHz = (double)_sampleRate / FftSize; // ~23.4 Hz per bin at 48 kHz
        int halfN = FftSize / 2;
        double invHalfN = 1.0 / (FftSize * 0.5);

        // 1. Real Spectral-Flux Beat / Kick / Clap Onset Detector (bins 1..90 -> 23 Hz .. 2.1 kHz)
        int kickEndBin = Math.Clamp((int)Math.Ceiling(145.0 / binHz), 3, 20);
        int fluxEndBin = Math.Clamp((int)Math.Ceiling(2000.0 / binHz), kickEndBin + 4, _prevMag.Length - 1);
        double kickEnergy = 0;
        double spectralFlux = 0;

        for (int k = 1; k <= fluxEndBin; k++)
        {
            double mag = Math.Sqrt(_fftReal[k] * _fftReal[k] + _fftImag[k] * _fftImag[k]) * invHalfN;
            double delta = mag - _prevMag[k];
            _prevMag[k] = mag;

            if (k <= kickEndBin)
            {
                kickEnergy += mag * mag;
                if (delta > 0) spectralFlux += delta * 2.2; // emphasize low-end kick onset
            }
            else if (delta > 0)
            {
                spectralFlux += delta * 0.65; // snare / handclap snap
            }
        }
        kickEnergy = Math.Sqrt(kickEnergy / Math.Max(1, kickEndBin));

        _kickBaseline = _kickBaseline * 0.87 + kickEnergy * 0.13;
        _fluxBaseline = _fluxBaseline * 0.86 + spectralFlux * 0.14;

        double kickRatio = kickEnergy / Math.Max(0.0025, _kickBaseline);
        double fluxRatio = spectralFlux / Math.Max(0.0020, _fluxBaseline);

        // Fire crisp beat onset ONLY when kick/clap genuinely exceeds local moving baseline!
        double kickHit = Math.Clamp((kickRatio - 1.12) * 1.45, 0.0, 1.0);
        double fluxHit = Math.Clamp((fluxRatio - 1.24) * 1.10, 0.0, 1.0);
        double rawOnset = Math.Max(kickHit, fluxHit * 0.85);

        // Instant attack on real beat hit, crisp natural decay between beats
        _beatPunch = rawOnset > _beatPunch
            ? _beatPunch * 0.15 + rawOnset * 0.85
            : _beatPunch * 0.72;
        if (_beatPunch < 0.008) _beatPunch = 0;

        // 2. Per-band 9-band musical spectrum with TRUE expansive dynamic range (no brick wall!)
        double frameMax = 0;
        for (int b = 0; b < InternalBands; b++)
        {
            int startBin = Math.Clamp((int)Math.Floor(BandEdges[b] / binHz), 1, halfN - 1);
            int endBin = Math.Clamp((int)Math.Ceiling(BandEdges[b + 1] / binHz), startBin, halfN - 1);

            double sumSq = 0;
            double maxBin = 0;
            int count = endBin - startBin + 1;

            for (int k = startBin; k <= endBin; k++)
            {
                double mag = Math.Sqrt(_fftReal[k] * _fftReal[k] + _fftImag[k] * _fftImag[k]) * invHalfN;
                sumSq += mag * mag;
                if (mag > maxBin) maxBin = mag;
            }

            double rms = Math.Sqrt(sumSq / Math.Max(1, count));
            double val = (rms * 0.55 + maxBin * 0.45) * BandWeights[b];
            _rawBands[b] = val;
            if (val > frameMax) frameMax = val;
        }

        // Gentle peak tracking (preserves loudness contrast between verse and chorus/drop!)
        if (frameMax > _agcPeak)
            _agcPeak = _agcPeak * 0.65 + frameMax * 0.35;
        else
            _agcPeak = Math.Max(0.015, _agcPeak * 0.996);

        double normDenom = Math.Max(0.018, _agcPeak * 1.18);
        double sens = Math.Clamp(sensitivity, 0.4, 2.5);

        for (int b = 0; b < InternalBands; b++)
        {
            double linear = Math.Clamp((_rawBands[b] / normDenom) * sens, 0.0, 1.35);

            // Subtract subtle noise floor and apply EXPANSIVE curve (Pow 1.55) so quiet gaps drop low
            // while real beats/vocals/claps shoot tall and crisp!
            double gated = Math.Max(0.0, linear - 0.08) / 0.92;
            _bandSlowAvg[b] = _bandSlowAvg[b] * 0.90 + gated * 0.10;
            double positiveTransient = Math.Max(0.0, gated - _bandSlowAvg[b] * 1.05) * 0.72;
            double shaped = Math.Clamp(Math.Pow(Math.Clamp(gated, 0.0, 1.15), 1.55) * 0.82 + positiveTransient, 0.0, 1.0);

            // Snappy attack (0.78), clean breathing release (0.38)
            double alpha = shaped > _smoothedBands[b] ? 0.78 : 0.38;
            _smoothedBands[b] = _smoothedBands[b] * (1.0 - alpha) + shaped * alpha;
        }

        double subRaw = Math.Max(_smoothedBands[0], _smoothedBands[1] * 0.90);
        _smoothedSubBass = subRaw > _smoothedSubBass
            ? _smoothedSubBass * 0.30 + subRaw * 0.70
            : _smoothedSubBass * 0.76 + subRaw * 0.24;

        return ProjectToStyle(style);
    }

    private double[] ProjectToStyle(string style)
    {
        if (style == "Bars5")
        {
            _out5[0] = _smoothedBands[0];
            _out5[1] = (_smoothedBands[1] + _smoothedBands[2]) * 0.5;
            _out5[2] = (_smoothedBands[3] + _smoothedBands[4]) * 0.5;
            _out5[3] = (_smoothedBands[5] + _smoothedBands[6]) * 0.5;
            _out5[4] = (_smoothedBands[7] + _smoothedBands[8]) * 0.5;
            return _out5;
        }
        if (style == "Wave9")
        {
            Array.Copy(_smoothedBands, _out9, InternalBands);
            return _out9;
        }
        // "Mirror7" (Center-Weighted 7 Independent Bands — ZERO cloned bars! Every bar tracks a distinct real instrument/frequency!)
        _out7[0] = _smoothedBands[7];                                       // Far-left:  Hi-Hat / Shimmer (5.2–9 kHz)
        _out7[1] = _smoothedBands[5];                                       // Mid-left:  Upper Vocal / Snare (1.45–2.8 kHz)
        _out7[2] = _smoothedBands[3];                                       // Inner-left: Body / Synth (360–720 Hz)
        _out7[3] = Math.Clamp(_smoothedBands[0] * 0.82 + _beatPunch * 0.35, 0, 1); // Center: Sub-Bass & Kick Drum (35–85 Hz + Beat Onset!)
        _out7[4] = _smoothedBands[1] * 0.65 + _smoothedBands[2] * 0.35;     // Inner-right: Bassline / Low-Mid (85–360 Hz)
        _out7[5] = _smoothedBands[4];                                       // Mid-right: Lead Vocal / Handclap (720–1450 Hz)
        _out7[6] = (_smoothedBands[6] * 0.65 + _smoothedBands[8] * 0.55);   // Far-right: Brilliance / Air (2.8–5.2 + 9–14.5 kHz)
        return _out7;
    }

    private static void ComputeFftInPlace(double[] real, double[] imag)
    {
        int n = real.Length;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2.0 * Math.PI / len;
            double wLenR = Math.Cos(angle);
            double wLenI = Math.Sin(angle);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wR = 1.0;
                double wI = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int even = i + k;
                    int odd = even + half;

                    double uR = real[even];
                    double uI = imag[even];
                    double tR = real[odd] * wR - imag[odd] * wI;
                    double tI = real[odd] * wI + imag[odd] * wR;

                    real[even] = uR + tR;
                    imag[even] = uI + tI;
                    real[odd] = uR - tR;
                    imag[odd] = uI - tI;

                    double nextWR = wR * wLenR - wI * wLenI;
                    wI = wR * wLenI + wI * wLenR;
                    wR = nextWR;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCapture();
    }
}
