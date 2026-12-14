using NAudio.Wave;

namespace MeetingRecorder.Services;

/// <summary>
/// The setup screen's input check — no file is written.
///
/// It reports more than a level, because "no signal" has two very different
/// causes and the operator cannot act on them the same way: a device that
/// never delivers a single buffer is the wrong device or one Windows is
/// withholding, while a device delivering buffers of silence is muted or
/// pointed away. <see cref="BuffersReceived"/> is what tells those apart.
///
/// Opening and closing happen on the thread pool, never on the UI thread
/// (#64): a driver that hangs in <c>waveInOpen</c> or <c>waveInReset</c> used
/// to freeze Setup the moment it opened. A newer <see cref="StartAsync"/> or a
/// <see cref="Stop"/> supersedes an open still in flight, which is then closed
/// as soon as it finishes.
/// </summary>
public sealed class InputLevelMeter : IDisposable
{
    private IWaveIn? _waveIn;
    private WaveFormat? _format;
    private int _generation;
    private Task _closing = Task.CompletedTask;

    public event Action<double>? LevelChanged;

    /// <summary>Buffers delivered since the last <see cref="StartAsync"/>. Zero means nothing is arriving.</summary>
    public long BuffersReceived { get; private set; }

    /// <summary>When the current device was opened, for the "is it late or is it dead" question.</summary>
    public DateTime StartedAt { get; private set; } = DateTime.MinValue;

    public bool IsRunning => _waveIn is not null;

    /// <summary>The format the device actually accepted, which is not always the one asked for.</summary>
    public string FormatDescription { get; private set; } = "";

    /// <summary>Completes once the last device this meter held has been released.</summary>
    public Task Closed => _closing;

    /// <summary>
    /// Open a device off the UI thread. Returns false when a later start or a
    /// stop superseded this one; throws <see cref="TimeoutException"/> when the
    /// device did not open in time, or whatever the driver refused with.
    /// Call from the UI thread only.
    /// </summary>
    public async Task<bool> StartAsync(int deviceNumber, TimeSpan timeout)
    {
        var generation = ++_generation;
        Release();

        AppPaths.Trace("Input check: opening device " + deviceNumber);
        var open = Task.Run(() =>
        {
            var device = AudioDevices.OpenAndStart(deviceNumber, out _, out var format);
            return (Device: device, Format: format);
        });

        if (await Task.WhenAny(open, Task.Delay(timeout)) != open)
        {
            _ = open.ContinueWith(t => AudioDevices.CloseInBackground(t.Result.Device),
                TaskContinuationOptions.OnlyOnRanToCompletion);
            AppPaths.Trace("Input check: device " + deviceNumber + " did not open within " +
                           timeout.TotalSeconds + " s");
            if (generation != _generation) return false;
            throw new TimeoutException("it did not answer within " + timeout.TotalSeconds +
                                       " s — try another input, or reconnect this one");
        }

        (IWaveIn Device, WaveFormat Format) opened;
        try
        {
            opened = await open;
        }
        catch (Exception ex)
        {
            AppPaths.Trace("Input check: device " + deviceNumber + " refused: " + ex.Message);
            if (generation != _generation) return false;
            throw;
        }

        if (generation != _generation)
        {
            _closing = AudioDevices.CloseInBackground(opened.Device);
            return false;
        }

        AppPaths.Trace("Input check: device " + deviceNumber + " open");
        _format = opened.Format;
        FormatDescription = opened.Format.SampleRate + " Hz · " +
                            (opened.Format.Channels == 1 ? "mono"
                                : opened.Format.Channels == 2 ? "stereo"
                                : opened.Format.Channels + " ch");
        BuffersReceived = 0;
        StartedAt = DateTime.UtcNow;
        _waveIn = opened.Device;
        _waveIn.DataAvailable += OnDataAvailable;
        return true;
    }

    public void Stop()
    {
        _generation++;
        Release();
    }

    private void Release()
    {
        var device = _waveIn;
        if (device is null) return;

        device.DataAvailable -= OnDataAvailable;
        _waveIn = null;
        _format = null;
        _closing = AudioDevices.CloseInBackground(device);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var format = _format;
        if (format is null) return;

        BuffersReceived++;
        LevelChanged?.Invoke(AudioCaptureService.ComputePeak(e.Buffer, e.BytesRecorded, format));
    }

    public void Dispose() => Stop();
}
