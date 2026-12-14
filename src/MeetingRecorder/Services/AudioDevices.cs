using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MeetingRecorder.Services;

/// <summary>
/// Opening a capture device, in one place, for both the setup meter and the
/// recorder — so the input the level check proves is exactly the input that
/// gets recorded.
///
/// Two things here exist because of real failures rather than tidiness:
///
///   - <b>The default entry.</b> The list used to start at WaveIn device 0,
///     which is simply the first device Windows enumerates and is often not
///     the microphone the user actually selected in Sound settings. Picking
///     it looks like a working setup that records silence. WAVE_MAPPER
///     (<see cref="DefaultDeviceNumber"/>) follows the system default, so the
///     out-of-the-box choice is the one Windows already considers correct.
///   - <b>Format fallback.</b> Asking every device for 44.1 kHz mono is a
///     guess. Plenty of USB and Bluetooth mics are natively 48 kHz stereo,
///     and a driver that refuses the requested format leaves the app open but
///     silent. Candidates are tried in order until one actually starts.
/// </summary>
public static class AudioDevices
{
    /// <summary>WAVE_MAPPER — whatever Windows currently calls the default input.</summary>
    public const int DefaultDeviceNumber = -1;

    /// <summary>System audio rather than a microphone. Opt-in; see AudioCaptureService.</summary>
    public const int LoopbackDeviceNumber = -2;

    /// <summary>Preferred first, then the formats real hardware most often insists on.</summary>
    public static IEnumerable<WaveFormat> CandidateFormats()
    {
        yield return new WaveFormat(44100, 16, 1);
        yield return new WaveFormat(48000, 16, 1);
        yield return new WaveFormat(44100, 16, 2);
        yield return new WaveFormat(48000, 16, 2);
        yield return new WaveFormat(16000, 16, 1);
    }

    public static IReadOnlyList<(int Id, string Name)> List()
    {
        var devices = new List<(int Id, string Name)> { (DefaultDeviceNumber, DefaultName()) };

        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            try
            {
                devices.Add((i, WaveInEvent.GetCapabilities(i).ProductName));
            }
            catch (Exception)
            {
                // A device can vanish between the count and the query.
            }
        }

        devices.Add((LoopbackDeviceNumber, "System audio (loopback)"));
        return devices;
    }

    public static string NameOf(int deviceNumber)
    {
        if (deviceNumber == DefaultDeviceNumber) return DefaultName();
        if (deviceNumber == LoopbackDeviceNumber) return LoopbackName();

        try
        {
            return WaveInEvent.GetCapabilities(deviceNumber).ProductName;
        }
        catch (Exception)
        {
            return "Input " + deviceNumber;
        }
    }

    /// <summary>
    /// Open a device and start it, falling back through
    /// <see cref="CandidateFormats"/> until one is accepted. Throws only when
    /// every candidate was refused.
    ///
    /// The caller subscribes to DataAvailable after this returns, so the first
    /// few milliseconds are dropped; that is the cost of learning which format
    /// the driver will actually take, and it lands before anything is marked.
    /// </summary>
    public static IWaveIn OpenAndStart(int deviceNumber, out string name, out WaveFormat format)
    {
        if (deviceNumber == LoopbackDeviceNumber)
        {
            var (loopback, loopbackFormat) = OpenLoopback();
            name = LoopbackName();
            format = loopbackFormat;
            return loopback;
        }

        name = NameOf(deviceNumber);
        Exception? refused = null;

        foreach (var candidate in CandidateFormats())
        {
            var device = new WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = candidate,
                BufferMilliseconds = 50,
            };

            try
            {
                device.StartRecording();
                format = candidate;
                return device;
            }
            catch (Exception ex)
            {
                refused = ex;
                try { device.Dispose(); } catch (Exception) { }
            }
        }

        throw refused ?? new InvalidOperationException(
            "\"" + name + "\" would not open in any supported format.");
    }

    /// <summary>How long the UI waits for system audio to open before giving up.</summary>
    private static readonly TimeSpan LoopbackOpenTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// System audio is opened on a thread-pool (MTA) thread, never on the UI
    /// thread (#62). NAudio's WASAPI capture creates its COM objects in the
    /// constructor and reads them from its own MTA capture thread; built on
    /// WPF's STA thread, every read is marshalled through the UI thread, and
    /// the Join in <c>Dispose</c> then waits on a thread that is waiting on
    /// the UI — the app freezes. Created in the MTA, nothing touches the UI.
    /// </summary>
    private static (IWaveIn Device, WaveFormat Format) OpenLoopback()
    {
        var open = Task.Run(() =>
        {
            var loopback = new WasapiLoopbackCapture();
            try
            {
                var format = loopback.WaveFormat;
                loopback.StartRecording();
                return ((IWaveIn)loopback, format);
            }
            catch (Exception)
            {
                try { loopback.Dispose(); } catch (Exception) { }
                throw;
            }
        });

        try
        {
            if (!open.Wait(LoopbackOpenTimeout))
            {
                // Whatever it eventually opens is closed off the UI thread.
                open.ContinueWith(t => Close(t.Result.Item1), TaskContinuationOptions.OnlyOnRanToCompletion);
                AppPaths.Note("System audio did not open within " + LoopbackOpenTimeout.TotalSeconds + " s.");
                throw new TimeoutException("System audio did not open — the playback device did not answer.");
            }
            return open.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is not null)
        {
            AppPaths.Note("System audio would not open: " + ex.InnerException.Message);
            throw ex.InnerException;
        }
    }

    /// <summary>
    /// Stop and release a device. A WASAPI capture is disposed on the thread
    /// pool, because its Dispose joins the capture thread and the UI thread
    /// must never wait on that (see <see cref="OpenLoopback"/>).
    /// </summary>
    public static void Close(IWaveIn device)
    {
        try { device.StopRecording(); } catch (Exception) { }

        if (device is WasapiCapture)
        {
            Task.Run(() =>
            {
                try { device.Dispose(); } catch (Exception) { }
            });
            return;
        }

        try { device.Dispose(); } catch (Exception) { }
    }

    /// <summary>
    /// Stop and release any device on the thread pool, for the Setup meter
    /// (#64): <c>waveInReset</c> and <c>waveInClose</c> can block inside a
    /// driver, and on the UI thread that is a frozen app.
    /// </summary>
    public static Task CloseInBackground(IWaveIn device) => Task.Run(() =>
    {
        try { device.StopRecording(); } catch (Exception) { }
        try { device.Dispose(); } catch (Exception) { }
    });

    /// <summary>
    /// <see cref="List"/> on the thread pool, or null when Windows audio did
    /// not answer within <paramref name="timeout"/> (#64).
    /// </summary>
    public static async Task<IReadOnlyList<(int Id, string Name)>?> ListAsync(TimeSpan timeout)
    {
        AppPaths.Trace("Input check: listing devices");
        var list = Task.Run(List);
        if (await Task.WhenAny(list, Task.Delay(timeout)) != list)
        {
            AppPaths.Trace("Input check: device list did not return within " + timeout.TotalSeconds + " s");
            return null;
        }

        var devices = await list;
        AppPaths.Trace("Input check: " + devices.Count + " devices");
        return devices;
    }

    private static string DefaultName()
    {
        try
        {
            var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            return "Windows default input · " + device.FriendlyName;
        }
        catch (Exception)
        {
            return "Windows default input";
        }
    }

    private static string LoopbackName()
    {
        try
        {
            var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return "System audio · " + device.FriendlyName;
        }
        catch (Exception)
        {
            return "System audio (loopback)";
        }
    }
}
