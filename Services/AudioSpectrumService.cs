using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Real-time 5-band FFT audio spectrum analyzer using Windows WASAPI Loopback Capture.
/// Drives equalizer bars directly from the actual frequencies (Sub-bass, Bass, Mids/Vocals,
/// Upper-Mids/Snare, Treble/Hi-Hats) playing on the user's default audio output.
/// </summary>
public sealed class AudioSpectrumService : IDisposable
{
    private const int FftSize = 1024;
    private const int BandCount = 5;

    private readonly object _bufferLock = new();
    private readonly float[] _ringBuffer = new float[FftSize];
    private readonly float[] _hannWindow = new float[FftSize];
    private readonly double[] _fftReal = new double[FftSize];
    private readonly double[] _fftImag = new double[FftSize];
    private readonly double[] _smoothedBands = new double[BandCount];
    private readonly double[] _bandSlowAvg = new double[BandCount];
    private readonly double[] _bandOutput = new double[BandCount];

    private int _ringWritePos;
    private int _sampleRate = 48000;
    private DateTime _lastNonSilentUtc = DateTime.MinValue;
    private double _agcPeak = 0.08;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _captureDevice;
    private string? _activeDeviceId;
    private DateTime _lastDeviceCheckUtc = DateTime.MinValue;
    private bool _disposed;

    public bool IsReceivingAudio => (DateTime.UtcNow - _lastNonSilentUtc).TotalMilliseconds < 180;

    public AudioSpectrumService()
    {
        for (int i = 0; i < FftSize; i++)
        {
            _hannWindow[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1))));
        }

        TryStartCapture();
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

        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt.Encoding == WaveFormatEncoding.Extensible && bytesPerSample == 4);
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
                    {
                        mono += BitConverter.ToSingle(e.Buffer, frameOffset + ch * 4);
                    }
                    mono /= channels;
                }
                else if (bytesPerSample == 2)
                {
                    for (int ch = 0; ch < channels; ch++)
                    {
                        mono += BitConverter.ToInt16(e.Buffer, frameOffset + ch * 2) / 32768f;
                    }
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
    /// Computes 5 normalized frequency band levels in [0..1] directly from the live audio stream.
    /// Compensates for low Windows master volume so beats remain vivid even at 10-20% volume.
    /// </summary>
    public double[] SampleFiveBands(float masterVolumeScalar, bool isMuted)
    {
        EnsureDefaultDevice();

        bool silent = isMuted || !IsReceivingAudio;
        if (silent)
        {
            for (int i = 0; i < BandCount; i++)
            {
                _smoothedBands[i] *= 0.72;
                if (_smoothedBands[i] < 0.005) _smoothedBands[i] = 0;
                _bandOutput[i] = _smoothedBands[i];
            }
            return _bandOutput;
        }

        // Compensate Windows volume scaling on WASAPI loopback output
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

        // Frequency band edges (Hz): Sub-bass, Bass, Vocals/Mid, Snare/Upper-Mid, Treble/Hi-Hat
        double[] bandMinHz = { 40, 150, 420, 1350, 4000 };
        double[] bandMaxHz = { 150, 420, 1350, 4000, 13500 };
        // Perceptual tilt weights (counteract pink-noise -3dB/oct slope in music)
        double[] bandWeights = { 0.78, 1.05, 1.45, 2.05, 2.85 };

        double binHz = (double)_sampleRate / FftSize;
        int halfN = FftSize / 2;
        double[] rawBands = new double[BandCount];
        double frameMax = 0;

        for (int b = 0; b < BandCount; b++)
        {
            int startBin = Math.Clamp((int)Math.Floor(bandMinHz[b] / binHz), 1, halfN - 1);
            int endBin = Math.Clamp((int)Math.Ceiling(bandMaxHz[b] / binHz), startBin, halfN - 1);

            // Mix RMS energy + bin peak so transient beats (kicks/snares/hi-hats) pop sharply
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
            double val = (rms * 0.65 + maxBin * 0.35) * bandWeights[b];
            rawBands[b] = val;
            if (val > frameMax) frameMax = val;
        }

        // Smooth Automatic Gain Control (AGC) so both loud remixes and chill acoustic tracks bounce nicely
        if (frameMax > _agcPeak)
            _agcPeak = _agcPeak * 0.70 + frameMax * 0.30;
        else
            _agcPeak = Math.Max(0.018, _agcPeak * 0.992);

        double normDenom = Math.Max(0.02, _agcPeak * 1.15);

        for (int b = 0; b < BandCount; b++)
        {
            double normalized = Math.Clamp(rawBands[b] / normDenom, 0.0, 1.25);

            // Subtle transient punch: highlight sudden beat spikes over steady background hum
            _bandSlowAvg[b] = _bandSlowAvg[b] * 0.90 + normalized * 0.10;
            double transientBoost = Math.Max(0.0, normalized - _bandSlowAvg[b] * 0.75) * 0.45;
            double shaped = Math.Clamp(Math.Pow(normalized, 0.85) * 0.82 + transientBoost, 0.0, 1.0);

            // Fast attack for crisp beat hits, smooth natural decay
            double alpha = shaped > _smoothedBands[b] ? 0.66 : 0.30;
            _smoothedBands[b] = _smoothedBands[b] * (1.0 - alpha) + shaped * alpha;
            _bandOutput[b] = _smoothedBands[b];
        }

        return _bandOutput;
    }

    private static void ComputeFftInPlace(double[] real, double[] imag)
    {
        int n = real.Length;

        // Bit-reversal permutation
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

        // Cooley-Tukey iterative butterfly stages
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
