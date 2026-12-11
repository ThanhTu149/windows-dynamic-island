using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Real-time 9-band FFT audio spectrum analyzer using Windows WASAPI Loopback Capture.
/// Supports 5-bar, 7-bar symmetric mirror, and 9-bar visualizer layouts, adjustable sensitivity,
/// and dedicated Sub-Bass punch output for reactive Bass Glow borders.
/// </summary>
public sealed class AudioSpectrumService : IDisposable
{
    private const int FftSize = 1024;
    private const int InternalBands = 9;

    private static readonly double[] BandEdges = { 40, 95, 180, 340, 650, 1250, 2400, 4600, 8500, 14000 };
    private static readonly double[] BandWeights = { 0.75, 0.88, 1.05, 1.25, 1.48, 1.78, 2.15, 2.65, 3.15 };

    private readonly object _bufferLock = new();
    private readonly float[] _ringBuffer = new float[FftSize];
    private readonly float[] _hannWindow = new float[FftSize];
    private readonly double[] _fftReal = new double[FftSize];
    private readonly double[] _fftImag = new double[FftSize];
    private readonly double[] _rawBands = new double[InternalBands];
    private readonly double[] _smoothedBands = new double[InternalBands];
    private readonly double[] _bandSlowAvg = new double[InternalBands];
    private readonly double[] _out5 = new double[5];
    private readonly double[] _out7 = new double[7];
    private readonly double[] _out9 = new double[9];

    private int _ringWritePos;
    private int _sampleRate = 48000;
    private DateTime _lastNonSilentUtc = DateTime.MinValue;
    private double _agcPeak = 0.08;
    private double _smoothedSubBass;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _captureDevice;
    private string? _activeDeviceId;
    private DateTime _lastDeviceCheckUtc = DateTime.MinValue;
    private bool _disposed;

    public bool IsReceivingAudio => (DateTime.UtcNow - _lastNonSilentUtc).TotalMilliseconds < 180;
    public double SubBassPunch => _smoothedSubBass;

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
        if (_disposed) return;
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
        if (_disposed) return;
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
    /// Computes real-time FFT spectrum levels mapped to the chosen visualizer style:
    /// "Bars5" (5 bands), "Mirror7" (7 symmetric mirror bands), or "Wave9" (9 fine bands).
    /// </summary>
    public double[] SampleSpectrum(float masterVolumeScalar, bool isMuted, string style, double sensitivity = 1.15)
    {
        EnsureDefaultDevice();

        bool silent = isMuted || !IsReceivingAudio;
        if (silent)
        {
            for (int i = 0; i < InternalBands; i++)
            {
                _smoothedBands[i] *= 0.72;
                if (_smoothedBands[i] < 0.005) _smoothedBands[i] = 0;
            }
            _smoothedSubBass *= 0.70;
            if (_smoothedSubBass < 0.005) _smoothedSubBass = 0;
            return ProjectToStyle(style);
        }

        float volComp = 1.0f / Math.Clamp(masterVolumeScalar, 0.06f, 1.0f);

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

        // 9 log-spaced musical frequency bands (40 Hz -> 14 kHz) — zero heap allocations per frame
        double binHz = (double)_sampleRate / FftSize;
        int halfN = FftSize / 2;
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
                double mag = Math.Sqrt(_fftReal[k] * _fftReal[k] + _fftImag[k] * _fftImag[k]) / (FftSize * 0.5);
                sumSq += mag * mag;
                if (mag > maxBin) maxBin = mag;
            }

            double rms = Math.Sqrt(sumSq / Math.Max(1, count));
            double val = (rms * 0.62 + maxBin * 0.38) * BandWeights[b];
            _rawBands[b] = val;
            if (val > frameMax) frameMax = val;
        }

        if (frameMax > _agcPeak)
            _agcPeak = _agcPeak * 0.70 + frameMax * 0.30;
        else
            _agcPeak = Math.Max(0.018, _agcPeak * 0.992);

        double normDenom = Math.Max(0.02, _agcPeak * 1.15);
        double sens = Math.Clamp(sensitivity, 0.4, 2.5);

        for (int b = 0; b < InternalBands; b++)
        {
            double normalized = Math.Clamp((_rawBands[b] / normDenom) * sens, 0.0, 1.35);

            _bandSlowAvg[b] = _bandSlowAvg[b] * 0.90 + normalized * 0.10;
            double transientBoost = Math.Max(0.0, normalized - _bandSlowAvg[b] * 0.75) * 0.48;
            double shaped = Math.Clamp(Math.Pow(normalized, 0.85) * 0.80 + transientBoost, 0.0, 1.0);

            double alpha = shaped > _smoothedBands[b] ? 0.66 : 0.30;
            _smoothedBands[b] = _smoothedBands[b] * (1.0 - alpha) + shaped * alpha;
        }

        // Dedicated sub-bass punch metric for reactive border glow
        double subRaw = Math.Max(_smoothedBands[0], _smoothedBands[1] * 0.92);
        double subPunch = Math.Clamp((subRaw - 0.35) * 1.65, 0.0, 1.0);
        _smoothedSubBass = subPunch > _smoothedSubBass
            ? _smoothedSubBass * 0.40 + subPunch * 0.60
            : _smoothedSubBass * 0.82 + subPunch * 0.18;

        return ProjectToStyle(style);
    }

    private double[] ProjectToStyle(string style)
    {
        if (style == "Bars5")
        {
            _out5[0] = Math.Max(_smoothedBands[0], _smoothedBands[1]);
            _out5[1] = Math.Max(_smoothedBands[2], _smoothedBands[3]);
            _out5[2] = (_smoothedBands[4] + _smoothedBands[5]) * 0.5;
            _out5[3] = Math.Max(_smoothedBands[6], _smoothedBands[7] * 0.9);
            _out5[4] = _smoothedBands[8];
            return _out5;
        }
        if (style == "Wave9")
        {
            Array.Copy(_smoothedBands, _out9, InternalBands);
            return _out9;
        }
        _out7[0] = _smoothedBands[8];
        _out7[1] = (_smoothedBands[6] + _smoothedBands[7]) * 0.5;
        _out7[2] = (_smoothedBands[3] + _smoothedBands[4]) * 0.5;
        _out7[3] = Math.Max(_smoothedBands[0], _smoothedBands[1]);
        _out7[4] = (_smoothedBands[2] + _smoothedBands[5]) * 0.5;
        _out7[5] = (_smoothedBands[6] + _smoothedBands[7]) * 0.5;
        _out7[6] = _smoothedBands[8];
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
        _disposed = true;
        StopCapture();
    }
}
