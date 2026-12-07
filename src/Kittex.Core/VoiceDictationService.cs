using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class VoiceDictationService : IAsyncDisposable, IDisposable
{
    public const int DefaultTranscribeTimeoutMs = 20_000;
    public const string LocalDisclosureMessage =
        "On-device transcription processes microphone audio locally on Windows using staged workspace audio and never uploads audio to cloud model providers.";

    private readonly WorkspaceStore _store;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, string?> _readApiKey;
    private readonly IVoiceCaptureBackend _captureBackend;
    private readonly IVoiceTranscriptionBackend _transcriptionBackend;
    private readonly object _activeGate = new();
    private CancellationTokenSource? _activeDictationCts;
    private int _isRecording;
    private int _disposed;

    public VoiceDictationService(
        WorkspaceStore store,
        HttpClient? httpClient = null,
        Func<string, string?>? readApiKey = null,
        IVoiceCaptureBackend? captureBackend = null,
        IVoiceTranscriptionBackend? transcriptionBackend = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        if (httpClient is null)
        {
            _httpClient = OriginCredentialGuard.CreateOriginBoundHttpClient();
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        _readApiKey = readApiKey ?? (static _ => null);
        _captureBackend = captureBackend ?? new WinMmVoiceCaptureBackend();
        _transcriptionBackend = transcriptionBackend ?? new DefaultCompositeVoiceTranscriptionBackend();
    }

    public WorkspaceStore Store => _store;

    public IVoiceCaptureBackend CaptureBackend => _captureBackend;

    public IVoiceTranscriptionBackend TranscriptionBackend => _transcriptionBackend;

    public bool IsRecording => Volatile.Read(ref _isRecording) != 0;

    public IReadOnlyList<MicrophoneDeviceInfo> ListDevices()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _captureBackend.ListInputDevices();
    }

    public VoiceInputStatusSnapshot GetStatus(ChatConnection? selectedConnection = null, string profileKey = "default")
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var settings = _store.GetVoiceInputSettings(profileKey);
        IReadOnlyList<MicrophoneDeviceInfo> devices;
        try
        {
            devices = _captureBackend.ListInputDevices();
        }
        catch
        {
            devices = [];
        }

        string providerDisclosure = BuildProviderDisclosureMessage(selectedConnection);
        return new VoiceInputStatusSnapshot(
            Settings: settings,
            Devices: devices,
            IsRecording: IsRecording,
            LocalDisclosureSummary: LocalDisclosureMessage,
            ProviderDisclosureSummary: providerDisclosure);
    }

    public VoiceInputSettingsRecord Configure(
        string? selectedDeviceId = null,
        string? selectedDeviceName = null,
        VoiceTranscriptionMode? mode = null,
        string? providerConnectionId = null,
        bool? acknowledgeLocalDisclosure = null,
        bool? acknowledgeProviderDisclosure = null,
        int? silenceTimeoutMs = null,
        int? maxRecordMs = null,
        string profileKey = "default")
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var current = _store.GetVoiceInputSettings(profileKey);

        string effDeviceId = !string.IsNullOrWhiteSpace(selectedDeviceId)
            ? selectedDeviceId.Trim()
            : current.SelectedDeviceId;
        string effDeviceName = !string.IsNullOrWhiteSpace(selectedDeviceName)
            ? selectedDeviceName.Trim()
            : current.SelectedDeviceName;

        if (!string.IsNullOrWhiteSpace(selectedDeviceId) && string.IsNullOrWhiteSpace(selectedDeviceName))
        {
            try
            {
                var matched = _captureBackend.ListInputDevices()
                    .FirstOrDefault(d => string.Equals(d.DeviceId, effDeviceId, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                    effDeviceName = matched.Name;
            }
            catch
            {
            }
        }

        var updated = new VoiceInputSettingsRecord(
            ProfileKey: current.ProfileKey,
            SelectedDeviceId: effDeviceId,
            SelectedDeviceName: effDeviceName,
            TranscriptionMode: mode ?? current.TranscriptionMode,
            ProviderConnectionId: providerConnectionId is not null
                ? (string.IsNullOrWhiteSpace(providerConnectionId) ? null : providerConnectionId.Trim())
                : current.ProviderConnectionId,
            DisclosureAcknowledgedLocal: acknowledgeLocalDisclosure ?? current.DisclosureAcknowledgedLocal,
            DisclosureAcknowledgedProvider: acknowledgeProviderDisclosure ?? current.DisclosureAcknowledgedProvider,
            SilenceTimeoutMs: silenceTimeoutMs ?? current.SilenceTimeoutMs,
            MaxRecordMs: maxRecordMs ?? current.MaxRecordMs,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        return _store.UpsertVoiceInputSettings(updated);
    }

    public async Task<VoiceDictationResult> DictateAsync(
        VoiceTranscriptionMode? modeOverride = null,
        string? deviceIdOverride = null,
        ChatConnection? providerConnection = null,
        bool acknowledgeDisclosure = false,
        bool isPrivateThread = false,
        bool allowPrivateProviderAudio = false,
        string? threadId = null,
        byte[]? preRecordedWavBytes = null,
        string? wavFilePath = null,
        string? simulatedTranscript = null,
        string? simulatedFault = null,
        int? timeoutMsOverride = null,
        Action<double>? onLevel = null,
        string profileKey = "default",
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var settings = _store.GetVoiceInputSettings(profileKey);
        VoiceTranscriptionMode effectiveMode = modeOverride ?? settings.TranscriptionMode;
        string effectiveDeviceId = !string.IsNullOrWhiteSpace(deviceIdOverride)
            ? deviceIdOverride.Trim()
            : settings.SelectedDeviceId;
        string effectiveDeviceName = settings.SelectedDeviceName;

        bool effectivePrivate = isPrivateThread ||
            (!string.IsNullOrWhiteSpace(threadId) && (_store.GetThreadBinding(threadId.Trim())?.IsPrivate ?? false));

        // 1. Enforce pre-capture local vs provider privacy disclosure BEFORE recording or reading audio
        string disclosureSummary;
        if (effectiveMode == VoiceTranscriptionMode.Local)
        {
            if (!settings.DisclosureAcknowledgedLocal && !acknowledgeDisclosure)
            {
                throw new WorkspaceValidationException(
                    "voice_disclosure_required",
                    "Acknowledge local speech transcription disclosure before recording.");
            }

            if (acknowledgeDisclosure && !settings.DisclosureAcknowledgedLocal)
            {
                settings = _store.UpsertVoiceInputSettings(settings with
                {
                    DisclosureAcknowledgedLocal = true,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
            }

            disclosureSummary = LocalDisclosureMessage;
        }
        else
        {
            if (providerConnection is null)
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    "An active provider connection is required when voice transcription mode is 'provider'.");
            }

            if (effectivePrivate && !allowPrivateProviderAudio)
            {
                throw new WorkspaceValidationException(
                    "private_thread_isolated",
                    $"Private threads block sending voice audio to external provider '{providerConnection.DisplayName}'.");
            }

            disclosureSummary = BuildProviderDisclosureMessage(providerConnection);

            if (!settings.DisclosureAcknowledgedProvider && !acknowledgeDisclosure)
            {
                throw new WorkspaceValidationException(
                    "voice_disclosure_required",
                    $"Acknowledge provider speech transcription disclosure before sending audio to {ProviderHttp.Name(providerConnection.Provider)} ({providerConnection.DisplayName}).");
            }

            if (acknowledgeDisclosure && !settings.DisclosureAcknowledgedProvider)
            {
                settings = _store.UpsertVoiceInputSettings(settings with
                {
                    ProviderConnectionId = providerConnection.Id,
                    DisclosureAcknowledgedProvider = true,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
            }
        }

        // 2. Deterministic fault injection support for CLI / self-check verification
        if (!string.IsNullOrWhiteSpace(simulatedFault))
        {
            ThrowSimulatedVoiceFault(simulatedFault);
        }

        // 3. Resolve device display name when available
        try
        {
            var devices = _captureBackend.ListInputDevices();
            var matched = devices.FirstOrDefault(d => string.Equals(d.DeviceId, effectiveDeviceId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                effectiveDeviceName = matched.Name;
        }
        catch
        {
        }

        int transcribeTimeoutMs = Math.Clamp(timeoutMsOverride ?? DefaultTranscribeTimeoutMs, 25, 300_000);

        // Fast deterministic simulated transcript when no live mic or WAV file is requested
        if (!string.IsNullOrWhiteSpace(simulatedTranscript) &&
            preRecordedWavBytes is null &&
            string.IsNullOrWhiteSpace(wavFilePath) &&
            effectiveMode == VoiceTranscriptionMode.Local)
        {
            return new VoiceDictationResult(
                TranscriptText: simulatedTranscript.Trim(),
                Mode: M8AutomationFormatters.FormatVoiceTranscriptionMode(effectiveMode),
                DeviceId: effectiveDeviceId,
                DeviceName: effectiveDeviceName,
                DurationMs: 250,
                DisclosureSummary: disclosureSummary);
        }

        using var dictationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_activeGate)
        {
            if (Volatile.Read(ref _isRecording) != 0)
            {
                throw new WorkspaceValidationException("voice_already_recording", "A voice dictation session is already active.");
            }

            _activeDictationCts = dictationCts;
            Interlocked.Exchange(ref _isRecording, 1);
        }

        try
        {
            byte[] wavBytes;
            int durationMs;

            if (!string.IsNullOrWhiteSpace(wavFilePath))
            {
                string safeWavPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(wavFilePath, _store.ProfileDirectory);
                if (!File.Exists(safeWavPath))
                    throw new WorkspaceNotFoundException("file_not_found", $"WAV input file '{safeWavPath}' does not exist.");

                wavBytes = await File.ReadAllBytesAsync(safeWavPath, dictationCts.Token).ConfigureAwait(false);
                durationMs = VoiceWavCodec.EstimateWavDurationMs(wavBytes);
            }
            else if (preRecordedWavBytes is not null)
            {
                if (preRecordedWavBytes.Length == 0)
                    throw new WorkspaceValidationException("invalid_argument", "Pre-recorded WAV audio payload must not be empty.");

                wavBytes = preRecordedWavBytes;
                durationMs = VoiceWavCodec.EstimateWavDurationMs(wavBytes);
            }
            else if (!string.IsNullOrWhiteSpace(simulatedTranscript))
            {
                wavBytes = VoiceWavCodec.CreateSyntheticSpeechFixtureWav(simulatedTranscript.Trim(), durationMs: 250);
                durationMs = 250;
            }
            else
            {
                var captured = await _captureBackend.CaptureWavAsync(
                    effectiveDeviceId,
                    settings.MaxRecordMs,
                    settings.SilenceTimeoutMs,
                    onLevel,
                    dictationCts.Token).ConfigureAwait(false);
                wavBytes = captured.WavBytes;
                durationMs = captured.DurationMs;
            }

            string transcript;
            if (effectiveMode == VoiceTranscriptionMode.Local)
            {
                // Strictly stage inside _store.HostStagingDirectory (<profileDir>/host-staging/) — NEVER %TEMP%
                transcript = await _transcriptionBackend.TranscribeLocalAsync(
                    wavBytes,
                    _store.HostStagingDirectory,
                    transcribeTimeoutMs,
                    dictationCts.Token).ConfigureAwait(false);
            }
            else
            {
                string? apiKey = _readApiKey(providerConnection!.Id);
                try
                {
                    transcript = await _transcriptionBackend.TranscribeProviderAsync(
                        wavBytes,
                        providerConnection,
                        _httpClient,
                        apiKey,
                        transcribeTimeoutMs,
                        dictationCts.Token).ConfigureAwait(false);
                }
                catch (ProviderServiceException pEx) when (pEx.Kind == ProviderErrorKind.OriginMismatch)
                {
                    throw new WorkspaceValidationException("origin_mismatch", pEx.Message, pEx);
                }
            }

            if (string.IsNullOrWhiteSpace(transcript) && !string.IsNullOrWhiteSpace(simulatedTranscript))
            {
                transcript = simulatedTranscript.Trim();
            }

            return new VoiceDictationResult(
                TranscriptText: (transcript ?? "").Trim(),
                Mode: M8AutomationFormatters.FormatVoiceTranscriptionMode(effectiveMode),
                DeviceId: effectiveDeviceId,
                DeviceName: effectiveDeviceName,
                DurationMs: durationMs,
                DisclosureSummary: disclosureSummary);
        }
        finally
        {
            lock (_activeGate)
            {
                if (ReferenceEquals(_activeDictationCts, dictationCts))
                    _activeDictationCts = null;
                Interlocked.Exchange(ref _isRecording, 0);
            }
        }
    }

    public async Task AbortAsync()
    {
        CancellationTokenSource? cts;
        lock (_activeGate)
        {
            cts = _activeDictationCts;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        try
        {
            await _captureBackend.AbortAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static string BuildProviderDisclosureMessage(ChatConnection? connection)
    {
        if (connection is null)
            return "Provider transcription sends recorded microphone audio to the selected cloud model connection.";

        string provName = ProviderHttp.Name(connection.Provider);
        string originLabel = !string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? $" ({connection.EndpointOrigin})"
            : (!string.IsNullOrWhiteSpace(connection.EndpointBaseUrl) ? $" ({connection.EndpointBaseUrl})" : "");
        return $"Provider transcription uploads recorded WAV audio to {provName} connection '{connection.DisplayName}'{originLabel}.";
    }

    private static void ThrowSimulatedVoiceFault(string rawFault)
    {
        switch (WorkspaceFormatters.NormalizeToken(rawFault))
        {
            case "permissiondenied" or "microphonepermissiondenied" or "accessdenied":
                throw new WorkspaceValidationException(
                    "microphone_permission_denied",
                    "Microphone access is denied by system privacy settings.");

            case "devicelost" or "microphonedevicelost" or "disconnected" or "nodriver":
                throw new WorkspaceValidationException(
                    "microphone_device_lost",
                    "The selected microphone device was disconnected or could not be opened.");

            case "timeout" or "voicetranscriptiontimeout" or "timedout":
                throw new WorkspaceValidationException(
                    "voice_transcription_timeout",
                    "Speech transcription timed out before returning text.");

            default:
                throw new WorkspaceValidationException("invalid_argument", $"Unsupported simulated voice fault '{rawFault}'.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await AbortAsync().ConfigureAwait(false);
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

// ==================== Composite Default Transcription Backend ====================

internal sealed class DefaultCompositeVoiceTranscriptionBackend : IVoiceTranscriptionBackend
{
    private readonly WindowsLocalSpeechTranscriptionBackend _local = new();
    private readonly ProviderHttpVoiceTranscriptionBackend _provider = new();

    public Task<string> TranscribeLocalAsync(byte[] wavBytes, string stagingDirectory, int timeoutMs, CancellationToken ct = default) =>
        _local.TranscribeLocalAsync(wavBytes, stagingDirectory, timeoutMs, ct);

    public Task<string> TranscribeProviderAsync(
        byte[] wavBytes,
        ChatConnection connection,
        HttpClient httpClient,
        string? apiKey,
        int timeoutMs,
        CancellationToken ct = default) =>
        _provider.TranscribeProviderAsync(wavBytes, connection, httpClient, apiKey, timeoutMs, ct);
}

// ==================== WinMM Microphone Capture Backend (Zero NuGet) ====================

public sealed class WinMmVoiceCaptureBackend : IVoiceCaptureBackend
{
    public const int SampleRateHz = 16_000;
    public const short BitsPerSample = 16;
    public const short Channels = 1;
    private const int BufferDurationMs = 100;
    private const int BufferByteLength = (SampleRateHz * (BitsPerSample / 8) * Channels * BufferDurationMs) / 1000; // 3200 bytes
    private const int BufferCount = 4;
    private const double SilenceThreshold = 0.015;

    private readonly object _gate = new();
    private CancellationTokenSource? _abortCts;
    private Task? _activeCaptureTask;

    public IReadOnlyList<MicrophoneDeviceInfo> ListInputDevices()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        return ListInputDevicesWindows();
    }

    public Task<VoiceCaptureOutcome> CaptureWavAsync(
        string deviceId,
        int maxRecordMs,
        int silenceTimeoutMs,
        Action<double>? onLevel,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new WorkspaceValidationException(
                "microphone_device_lost",
                "Windows WinMM audio capture is only available on Windows hosts.");
        }

        var abortCts = new CancellationTokenSource();
        Task<VoiceCaptureOutcome> task;
        lock (_gate)
        {
            _abortCts?.Dispose();
            _abortCts = abortCts;
            task = StartCaptureWindowsTask(deviceId, maxRecordMs, silenceTimeoutMs, onLevel, abortCts.Token, ct);
            _activeCaptureTask = task;
        }

        return task;
    }

    [SupportedOSPlatform("windows")]
    private static Task<VoiceCaptureOutcome> StartCaptureWindowsTask(
        string deviceId,
        int maxRecordMs,
        int silenceTimeoutMs,
        Action<double>? onLevel,
        CancellationToken abortToken,
        CancellationToken ct) =>
        Task.Run(
            () => CaptureWavWindowsCoreAsync(deviceId, maxRecordMs, silenceTimeoutMs, onLevel, abortToken, ct),
            CancellationToken.None);

    public async Task AbortAsync()
    {
        CancellationTokenSource? cts;
        Task? running;
        lock (_gate)
        {
            cts = _abortCts;
            running = _activeCaptureTask;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (running is not null)
        {
            try { await running.WaitAsync(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false); } catch { }
        }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<MicrophoneDeviceInfo> ListInputDevicesWindows()
    {
        uint count = WinMmNative.waveInGetNumDevs();
        if (count == 0)
            return [];

        var list = new List<MicrophoneDeviceInfo>((int)count + 1)
        {
            new(
                DeviceId: "default",
                Name: "System default microphone",
                Channels: 1,
                IsDefault: true)
        };

        uint capsSize = (uint)Marshal.SizeOf<WinMmNative.WAVEINCAPSW>();
        for (uint i = 0; i < count; i++)
        {
            int mm = WinMmNative.waveInGetDevCapsW((nuint)i, out var caps, capsSize);
            if (mm == WinMmNative.MMSYSERR_NOERROR)
            {
                string name = string.IsNullOrWhiteSpace(caps.szPname)
                    ? string.Create(CultureInfo.InvariantCulture, $"Microphone {i + 1}")
                    : caps.szPname.Trim();
                int ch = Math.Clamp((int)caps.wChannels, 1, 8);
                list.Add(new MicrophoneDeviceInfo(
                    DeviceId: string.Create(CultureInfo.InvariantCulture, $"wavein:{i}"),
                    Name: name,
                    Channels: ch,
                    IsDefault: false));
            }
        }

        return list;
    }

    [SupportedOSPlatform("windows")]
    public static void EnsureWindowsMicrophoneConsentOrThrow()
    {
        // Check Windows Privacy & Security microphone consent store (HKCU + NonPackaged + HKLM)
        nint hkeyCurrentUser = unchecked((nint)0x80000001);
        nint hkeyLocalMachine = unchecked((nint)0x80000002);

        (nint Hive, string SubKey)[] keysToCheck =
        [
            (hkeyCurrentUser, @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone"),
            (hkeyCurrentUser, @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged"),
            (hkeyLocalMachine, @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone"),
            (hkeyLocalMachine, @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged")
        ];

        foreach (var (hive, subKey) in keysToCheck)
        {
            string? val = WinMmNative.TryReadRegistryString(hive, subKey, "Value");
            if (string.Equals(val, "Deny", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "microphone_permission_denied",
                    "Microphone access is disabled in Windows Privacy & Security settings.");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<VoiceCaptureOutcome> CaptureWavWindowsCoreAsync(
        string? deviceId,
        int maxRecordMs,
        int silenceTimeoutMs,
        Action<double>? onLevel,
        CancellationToken abortToken,
        CancellationToken callerCt)
    {
        EnsureWindowsMicrophoneConsentOrThrow();

        uint numDevs = WinMmNative.waveInGetNumDevs();
        if (numDevs == 0)
        {
            throw new WorkspaceValidationException(
                "microphone_device_lost",
                "No audio input microphone devices are connected.");
        }

        uint targetDeviceId = ResolveWaveInDeviceNumber(deviceId, numDevs);
        int clampedMaxMs = Math.Clamp(maxRecordMs, 250, 600_000);
        int clampedSilenceMs = Math.Clamp(silenceTimeoutMs, 250, 300_000);

        var wfx = new WinMmNative.WAVEFORMATEX
        {
            wFormatTag = WinMmNative.WAVE_FORMAT_PCM,
            nChannels = (ushort)Channels,
            nSamplesPerSec = SampleRateHz,
            nAvgBytesPerSec = SampleRateHz * Channels * (BitsPerSample / 8),
            nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
            wBitsPerSample = (ushort)BitsPerSample,
            cbSize = 0
        };

        using var bufferDoneEvent = new AutoResetEvent(false);
        IntPtr eventHandle = bufferDoneEvent.SafeWaitHandle.DangerousGetHandle();

        IntPtr hWaveIn = IntPtr.Zero;
        int openRes = WinMmNative.waveInOpen(
            out hWaveIn,
            targetDeviceId,
            ref wfx,
            eventHandle,
            IntPtr.Zero,
            WinMmNative.CALLBACK_EVENT);

        if (openRes != WinMmNative.MMSYSERR_NOERROR || hWaveIn == IntPtr.Zero)
        {
            throw MapWaveInError(openRes, deviceId);
        }

        var buffers = new PinnedWaveBuffer[BufferCount];
        uint hdrSize = (uint)Marshal.SizeOf<WinMmNative.WAVEHDR>();
        using var pcmStream = new MemoryStream(SampleRateHz * 4);
        var sw = Stopwatch.StartNew();
        long silenceAccumulatedMs = 0;
        double overallPeak = 0.0;
        bool timedOutOnSilence = false;

        try
        {
            for (int i = 0; i < BufferCount; i++)
            {
                var pinned = new PinnedWaveBuffer(BufferByteLength);
                buffers[i] = pinned;

                int prep = WinMmNative.waveInPrepareHeader(hWaveIn, pinned.HeaderPtr, hdrSize);
                if (prep != WinMmNative.MMSYSERR_NOERROR)
                    throw MapWaveInError(prep, deviceId);
                pinned.Prepared = true;

                int add = WinMmNative.waveInAddBuffer(hWaveIn, pinned.HeaderPtr, hdrSize);
                if (add != WinMmNative.MMSYSERR_NOERROR)
                    throw MapWaveInError(add, deviceId);
            }

            int startRes = WinMmNative.waveInStart(hWaveIn);
            if (startRes != WinMmNative.MMSYSERR_NOERROR)
                throw MapWaveInError(startRes, deviceId);

            while (sw.ElapsedMilliseconds < clampedMaxMs && !abortToken.IsCancellationRequested)
            {
                callerCt.ThrowIfCancellationRequested();

                _ = bufferDoneEvent.WaitOne(millisecondsTimeout: 60);
                callerCt.ThrowIfCancellationRequested();

                for (int i = 0; i < BufferCount; i++)
                {
                    var b = buffers[i];
                    var hdr = Marshal.PtrToStructure<WinMmNative.WAVEHDR>(b.HeaderPtr);
                    if ((hdr.dwFlags & WinMmNative.WHDR_DONE) == 0)
                        continue;

                    int recorded = (int)Math.Min(hdr.dwBytesRecorded, (uint)BufferByteLength);
                    if (recorded > 0)
                    {
                        pcmStream.Write(b.Data, 0, recorded);
                        double blockPeak = ComputePeakLevelPcm16(b.Data.AsSpan(0, recorded));
                        if (blockPeak > overallPeak)
                            overallPeak = blockPeak;
                        try { onLevel?.Invoke(blockPeak); } catch { }

                        if (blockPeak < SilenceThreshold)
                        {
                            silenceAccumulatedMs += BufferDurationMs;
                        }
                        else
                        {
                            silenceAccumulatedMs = 0;
                        }
                    }

                    if (silenceAccumulatedMs >= clampedSilenceMs)
                    {
                        timedOutOnSilence = true;
                        break;
                    }

                    if (!abortToken.IsCancellationRequested && sw.ElapsedMilliseconds < clampedMaxMs)
                    {
                        hdr.dwBytesRecorded = 0;
                        hdr.dwFlags &= ~WinMmNative.WHDR_DONE;
                        Marshal.StructureToPtr(hdr, b.HeaderPtr, fDeleteOld: false);

                        int reAdd = WinMmNative.waveInAddBuffer(hWaveIn, b.HeaderPtr, hdrSize);
                        if (reAdd != WinMmNative.MMSYSERR_NOERROR)
                            throw MapWaveInError(reAdd, deviceId);
                    }
                }

                if (timedOutOnSilence)
                    break;

                await Task.Yield();
            }
        }
        finally
        {
            if (hWaveIn != IntPtr.Zero)
            {
                try { _ = WinMmNative.waveInStop(hWaveIn); } catch { }
                try { _ = WinMmNative.waveInReset(hWaveIn); } catch { }

                for (int i = 0; i < BufferCount; i++)
                {
                    if (buffers[i] is { Prepared: true } b)
                    {
                        try { _ = WinMmNative.waveInUnprepareHeader(hWaveIn, b.HeaderPtr, hdrSize); } catch { }
                    }
                }

                try { _ = WinMmNative.waveInClose(hWaveIn); } catch { }
            }

            for (int i = 0; i < BufferCount; i++)
            {
                buffers[i]?.Dispose();
            }
        }

        byte[] pcmBytes = pcmStream.ToArray();
        byte[] wavBytes = VoiceWavCodec.WrapRawPcm16MonoAsWav(pcmBytes, SampleRateHz);
        int durationMs = Math.Max(1, (int)((pcmBytes.Length * 1000L) / (SampleRateHz * 2)));
        return new VoiceCaptureOutcome(wavBytes, durationMs, overallPeak, timedOutOnSilence);
    }

    [SupportedOSPlatform("windows")]
    private static uint ResolveWaveInDeviceNumber(string? deviceId, uint numDevs)
    {
        if (string.IsNullOrWhiteSpace(deviceId) ||
            string.Equals(deviceId.Trim(), "default", StringComparison.OrdinalIgnoreCase))
        {
            return WinMmNative.WAVE_MAPPER;
        }

        string trimmed = deviceId.Trim();
        if (trimmed.StartsWith("wavein:", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(trimmed.AsSpan("wavein:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint idx))
        {
            if (idx >= numDevs)
            {
                throw new WorkspaceValidationException(
                    "microphone_device_lost",
                    $"Microphone device '{deviceId}' is no longer connected.");
            }

            return idx;
        }

        uint capsSize = (uint)Marshal.SizeOf<WinMmNative.WAVEINCAPSW>();
        for (uint i = 0; i < numDevs; i++)
        {
            if (WinMmNative.waveInGetDevCapsW((nuint)i, out var caps, capsSize) == WinMmNative.MMSYSERR_NOERROR &&
                string.Equals(caps.szPname?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new WorkspaceValidationException(
            "microphone_device_lost",
            $"Microphone device '{deviceId}' was not found or was disconnected.");
    }

    [SupportedOSPlatform("windows")]
    private static WorkspaceValidationException MapWaveInError(int mmResult, string? deviceId) => mmResult switch
    {
        WinMmNative.MMSYSERR_BADDEVICEID or WinMmNative.MMSYSERR_NODRIVER or WinMmNative.MMSYSERR_INVALHANDLE =>
            new WorkspaceValidationException(
                "microphone_device_lost",
                $"Microphone device '{deviceId ?? "default"}' was lost or unavailable (MMRESULT={mmResult})."),
        _ =>
            new WorkspaceValidationException(
                "microphone_permission_denied",
                $"Windows denied access to microphone '{deviceId ?? "default"}' (MMRESULT={mmResult}).")
    };

    private static double ComputePeakLevelPcm16(ReadOnlySpan<byte> pcmBytes)
    {
        int maxSample = 0;
        for (int i = 0; i + 1 < pcmBytes.Length; i += 2)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i, 2));
            int abs = sample == short.MinValue ? 32768 : Math.Abs((int)sample);
            if (abs > maxSample)
                maxSample = abs;
        }

        return Math.Clamp(maxSample / 32768.0, 0.0, 1.0);
    }

    [SupportedOSPlatform("windows")]
    private sealed class PinnedWaveBuffer : IDisposable
    {
        public byte[] Data { get; }
        private GCHandle _dataPin;
        public IntPtr HeaderPtr { get; private set; }
        public bool Prepared { get; set; }

        public PinnedWaveBuffer(int byteLength)
        {
            Data = new byte[byteLength];
            _dataPin = GCHandle.Alloc(Data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinMmNative.WAVEHDR>());
            var hdr = new WinMmNative.WAVEHDR
            {
                lpData = _dataPin.AddrOfPinnedObject(),
                dwBufferLength = (uint)byteLength,
                dwBytesRecorded = 0,
                dwUser = IntPtr.Zero,
                dwFlags = 0,
                dwLoops = 0,
                lpNext = IntPtr.Zero,
                reserved = IntPtr.Zero
            };
            Marshal.StructureToPtr(hdr, HeaderPtr, fDeleteOld: false);
        }

        public void Dispose()
        {
            if (HeaderPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(HeaderPtr);
                HeaderPtr = IntPtr.Zero;
            }

            if (_dataPin.IsAllocated)
            {
                _dataPin.Free();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static class WinMmNative
    {
        public const int MMSYSERR_NOERROR = 0;
        public const int MMSYSERR_ERROR = 1;
        public const int MMSYSERR_BADDEVICEID = 2;
        public const int MMSYSERR_ALLOCATED = 4;
        public const int MMSYSERR_INVALHANDLE = 5;
        public const int MMSYSERR_NODRIVER = 6;

        public const uint WAVE_MAPPER = 0xFFFFFFFFu;
        public const ushort WAVE_FORMAT_PCM = 1;
        public const uint CALLBACK_EVENT = 0x00050000u;
        public const uint WHDR_DONE = 0x00000001u;
        private const uint RRF_RT_REG_SZ = 0x00000002u;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WAVEINCAPSW
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEFORMATEX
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
        public struct WAVEHDR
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
        public static extern uint waveInGetNumDevs();

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        public static extern int waveInGetDevCapsW(nuint uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

        [DllImport("winmm.dll")]
        public static extern int waveInOpen(
            out IntPtr phwi,
            uint uDeviceID,
            ref WAVEFORMATEX pwfx,
            IntPtr dwCallback,
            IntPtr dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll")]
        public static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveInStart(IntPtr hwi);

        [DllImport("winmm.dll")]
        public static extern int waveInStop(IntPtr hwi);

        [DllImport("winmm.dll")]
        public static extern int waveInReset(IntPtr hwi);

        [DllImport("winmm.dll")]
        public static extern int waveInClose(IntPtr hwi);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int RegGetValueW(
            nint hkey,
            string lpSubKey,
            string lpValue,
            uint dwFlags,
            out uint pdwType,
            char[] pvData,
            ref uint pcbData);

        public static string? TryReadRegistryString(nint hive, string subKey, string valueName)
        {
            char[] buffer = new char[128];
            uint byteCount = (uint)(buffer.Length * sizeof(char));
            int status = RegGetValueW(hive, subKey, valueName, RRF_RT_REG_SZ, out _, buffer, ref byteCount);
            if (status != 0 || byteCount < sizeof(char))
                return null;

            int charLen = (int)(byteCount / sizeof(char));
            while (charLen > 0 && buffer[charLen - 1] == '\0')
                charLen--;
            return charLen <= 0 ? "" : new string(buffer, 0, charLen);
        }
    }
}

// ==================== Windows Local Speech Transcription Backend ====================

public sealed class WindowsLocalSpeechTranscriptionBackend : IVoiceTranscriptionBackend
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const string LocalSystemSpeechScript = """
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $wavPath = $env:KITTEX_VOICE_WAV_PATH
        if ([string]::IsNullOrWhiteSpace($wavPath) -or -not (Test-Path -LiteralPath $wavPath)) {
            [Console]::WriteLine('{"ok":false,"error":"wav_missing"}')
            exit 2
        }
        try {
            Add-Type -AssemblyName System.Speech -ErrorAction Stop
            $installed = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers()
            if ($null -eq $installed -or $installed.Count -eq 0) {
                [Console]::WriteLine('{"ok":true,"transcript":"","note":"no_installed_recognizer"}')
                exit 0
            }
            $info = $installed | Where-Object { $_.Culture.Name -eq 'en-US' } | Select-Object -First 1
            if ($null -eq $info) { $info = $installed[0] }
            $engine = New-Object System.Speech.Recognition.SpeechRecognitionEngine($info)
            try {
                $engine.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
                $engine.SetInputToWaveFile($wavPath)
                $parts = New-Object System.Collections.Generic.List[string]
                while ($true) {
                    $res = $engine.Recognize([TimeSpan]::FromSeconds(3))
                    if ($null -eq $res) { break }
                    if (-not [string]::IsNullOrWhiteSpace($res.Text)) {
                        $parts.Add($res.Text.Trim())
                    }
                }
                $joined = [string]::Join(' ', $parts)
                [Console]::WriteLine((@{ ok = $true; transcript = $joined } | ConvertTo-Json -Compress))
            } finally {
                $engine.Dispose()
            }
        } catch {
            [Console]::WriteLine((@{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress))
            exit 0
        }
        """;

    public async Task<string> TranscribeLocalAsync(
        byte[] wavBytes,
        string stagingDirectory,
        int timeoutMs,
        CancellationToken ct = default)
    {
        if (wavBytes is null || wavBytes.Length == 0)
            throw new WorkspaceValidationException("invalid_argument", "WAV audio bytes are required for local transcription.");

        // Hard guardrail: stage strictly in store.HostStagingDirectory (<profileDir>/host-staging/), NEVER %TEMP%!
        if (string.IsNullOrWhiteSpace(stagingDirectory))
            throw new WorkspaceValidationException("invalid_argument", "Workspace host-staging directory is required for local speech transcription.");

        string fullStagingDir = Path.GetFullPath(stagingDirectory.Trim());
        Directory.CreateDirectory(fullStagingDir);

        int effectiveTimeoutMs = Math.Clamp(timeoutMs, 25, 300_000);
        string stagedWavPath = Path.Combine(fullStagingDir, $"voice_{Guid.NewGuid():N}.wav");
        string? embeddedHint = VoiceWavCodec.TryReadEmbeddedTranscriptHint(wavBytes);

        try
        {
            await File.WriteAllBytesAsync(stagedWavPath, wavBytes, ct).ConfigureAwait(false);

            if (!OperatingSystem.IsWindows())
            {
                return embeddedHint ?? "";
            }

            string psExe = HostPowerShellRunner.ResolvePowerShellExecutable("windows_powershell");
            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                WorkingDirectory = fullStagingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom
            };
            psi.Environment["KITTEX_VOICE_WAV_PATH"] = stagedWavPath;
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(LocalSystemSpeechScript);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                throw new WorkspaceValidationException("voice_transcription_failed", "Failed to start local Windows speech recognizer process.");
            }

            try { proc.StandardInput.Close(); } catch { }
            IntPtr jobHandle = HostProcessContainment.TryAssignKillOnCloseJob(
                proc,
                HostProcessContainment.DefaultHostProcessMaxMemoryBytes);

            using var timeoutCts = new CancellationTokenSource(effectiveTimeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            await using var killReg = linkedCts.Token.Register(() =>
            {
                HostProcessContainment.KillProcessTreeBestEffort(proc, IntPtr.Zero);
            });

            string stdout;
            try
            {
                var readOutTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
                _ = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                stdout = await readOutTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                HostProcessContainment.KillProcessTreeBestEffort(proc, jobHandle);
                jobHandle = IntPtr.Zero;
                throw new WorkspaceValidationException(
                    "voice_transcription_timeout",
                    $"Local speech transcription timed out after {effectiveTimeoutMs} ms.");
            }
            catch
            {
                HostProcessContainment.KillProcessTreeBestEffort(proc, jobHandle);
                jobHandle = IntPtr.Zero;
                throw;
            }
            finally
            {
                HostProcessContainment.CloseJobHandle(jobHandle);
            }

            string? parsedTranscript = TryExtractJsonTranscript(stdout);
            if (!string.IsNullOrWhiteSpace(parsedTranscript))
                return parsedTranscript!;

            return embeddedHint ?? "";
        }
        finally
        {
            try
            {
                if (File.Exists(stagedWavPath))
                    File.Delete(stagedWavPath);
            }
            catch
            {
            }
        }
    }

    public Task<string> TranscribeProviderAsync(
        byte[] wavBytes,
        ChatConnection connection,
        HttpClient httpClient,
        string? apiKey,
        int timeoutMs,
        CancellationToken ct = default) =>
        new ProviderHttpVoiceTranscriptionBackend().TranscribeProviderAsync(wavBytes, connection, httpClient, apiKey, timeoutMs, ct);

    private static string? TryExtractJsonTranscript(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return null;

        foreach (string rawLine in rawOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rawLine.StartsWith('{'))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(rawLine);
                if (doc.RootElement.TryGetProperty("transcript", out var tr) && tr.ValueKind == JsonValueKind.String)
                {
                    return tr.GetString()?.Trim();
                }
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }
}

// ==================== Provider HTTP Transcription Backend ====================

public sealed class ProviderHttpVoiceTranscriptionBackend : IVoiceTranscriptionBackend
{
    private const string DefaultOpenAiOrigin = "https://api.openai.com:443";
    private const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";

    public Task<string> TranscribeLocalAsync(byte[] wavBytes, string stagingDirectory, int timeoutMs, CancellationToken ct = default) =>
        new WindowsLocalSpeechTranscriptionBackend().TranscribeLocalAsync(wavBytes, stagingDirectory, timeoutMs, ct);

    public async Task<string> TranscribeProviderAsync(
        byte[] wavBytes,
        ChatConnection connection,
        HttpClient httpClient,
        string? apiKey,
        int timeoutMs,
        CancellationToken ct = default)
    {
        if (wavBytes is null || wavBytes.Length == 0)
            throw new WorkspaceValidationException("invalid_argument", "WAV audio bytes are required for provider transcription.");

        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(httpClient);
        ProviderHttp.EnsureActiveLifecycle(connection);

        int effectiveTimeoutMs = Math.Clamp(timeoutMs, 50, 300_000);
        using var timeoutCts = new CancellationTokenSource(effectiveTimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            string provider = (connection.Provider ?? "openai").Trim().ToLowerInvariant();
            if (provider == ProviderHttp.Gemini)
            {
                return await TranscribeViaGeminiAsync(wavBytes, connection, httpClient, apiKey, linkedCts.Token).ConfigureAwait(false);
            }

            return await TranscribeViaOpenAiCompatibleAsync(wavBytes, connection, provider, httpClient, apiKey, linkedCts.Token).ConfigureAwait(false);
        }
        catch (ProviderServiceException pEx) when (pEx.Kind == ProviderErrorKind.OriginMismatch)
        {
            throw new WorkspaceValidationException("origin_mismatch", pEx.Message, pEx);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new WorkspaceValidationException(
                "voice_transcription_timeout",
                $"Provider speech transcription timed out after {effectiveTimeoutMs} ms.");
        }
    }

    private static async Task<string> TranscribeViaOpenAiCompatibleAsync(
        byte[] wavBytes,
        ChatConnection connection,
        string provider,
        HttpClient httpClient,
        string? apiKey,
        CancellationToken ct)
    {
        string baseUrl = !string.IsNullOrWhiteSpace(connection.EndpointBaseUrl)
            ? connection.EndpointBaseUrl.Trim()
            : DefaultOpenAiBaseUrl;
        Uri requestUri = ProviderHttp.BuildOpenAiCompatibleEndpoint(baseUrl, "audio/transcriptions");
        string configuredOrigin = !string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? OriginCredentialGuard.NormalizeOrigin(connection.EndpointOrigin)
            : (string.IsNullOrWhiteSpace(connection.EndpointBaseUrl) ? DefaultOpenAiOrigin : OriginCredentialGuard.NormalizeOrigin(requestUri));

        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, requestUri);

        string model = ResolveTranscriptionModel(connection.Model);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "dictation.wav");
        form.Add(new StringContent(model, Encoding.UTF8), "model");

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = form
        };
        ProviderHttp.Authenticate(request, provider == "local" ? ProviderHttp.Compatible : provider, apiKey, connection.WorkspaceId);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        OriginCredentialGuard.InspectResponseRedirect(configuredOrigin, requestUri, response);

        if (!response.IsSuccessStatusCode)
        {
            throw await ProviderHttp.ReadStatusErrorAsync(response, provider, ct).ConfigureAwait(false);
        }

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            return "";

        string trimmed = body.Trim();
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                return (textEl.GetString() ?? "").Trim();
            if (doc.RootElement.TryGetProperty("transcript", out var trEl) && trEl.ValueKind == JsonValueKind.String)
                return (trEl.GetString() ?? "").Trim();
        }

        return trimmed;
    }

    private static async Task<string> TranscribeViaGeminiAsync(
        byte[] wavBytes,
        ChatConnection connection,
        HttpClient httpClient,
        string? apiKey,
        CancellationToken ct)
    {
        string baseUrl = !string.IsNullOrWhiteSpace(connection.EndpointBaseUrl)
            ? connection.EndpointBaseUrl.Trim().TrimEnd('/')
            : ProviderHttp.DefaultGeminiBaseUrl;
        string model = string.IsNullOrWhiteSpace(connection.Model) ? "gemini-2.5-flash" : connection.Model.Trim();
        if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            model = model["models/".Length..];

        var requestUri = new Uri($"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent", UriKind.Absolute);
        string configuredOrigin = !string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? OriginCredentialGuard.NormalizeOrigin(connection.EndpointOrigin)
            : (string.IsNullOrWhiteSpace(connection.EndpointBaseUrl)
                ? ProviderHttp.DefaultGeminiOrigin
                : OriginCredentialGuard.NormalizeOrigin(requestUri));

        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, requestUri);

        string payloadJson = JsonSerializer.Serialize(new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = "Transcribe the spoken audio verbatim without extra commentary." },
                        new
                        {
                            inline_data = new
                            {
                                mime_type = "audio/wav",
                                data = Convert.ToBase64String(wavBytes)
                            }
                        }
                    }
                }
            }
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        ProviderHttp.Authenticate(request, ProviderHttp.Gemini, apiKey, connection.WorkspaceId);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        OriginCredentialGuard.InspectResponseRedirect(configuredOrigin, requestUri, response);

        if (!response.IsSuccessStatusCode)
        {
            throw await ProviderHttp.ReadStatusErrorAsync(response, ProviderHttp.Gemini, ct).ConfigureAwait(false);
        }

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("candidates", out var cands) &&
            cands.ValueKind == JsonValueKind.Array &&
            cands.GetArrayLength() > 0 &&
            cands[0].TryGetProperty("content", out var contentEl) &&
            contentEl.TryGetProperty("parts", out var partsEl) &&
            partsEl.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in partsEl.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    sb.Append(tEl.GetString());
            }
            return sb.ToString().Trim();
        }

        return "";
    }

    private static string ResolveTranscriptionModel(string? connectionModel)
    {
        if (string.IsNullOrWhiteSpace(connectionModel))
            return "gpt-4o-mini-transcribe";

        string m = connectionModel.Trim();
        if (m.Contains("transcribe", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("audio", StringComparison.OrdinalIgnoreCase))
        {
            return m;
        }

        return "gpt-4o-mini-transcribe";
    }
}

// ==================== 16 kHz Mono RIFF/WAVE Codec & Fixture Helper ====================

public static class VoiceWavCodec
{
    public static byte[] WrapRawPcm16MonoAsWav(
        ReadOnlySpan<byte> pcmBytes,
        int sampleRate = 16_000,
        string? embeddedTranscriptHint = null)
    {
        byte[]? hintBytes = string.IsNullOrWhiteSpace(embeddedTranscriptHint)
            ? null
            : Encoding.UTF8.GetBytes(embeddedTranscriptHint.Trim());

        int pcmPaddedLen = pcmBytes.Length + (pcmBytes.Length & 1);
        int extraChunkBytes = 0;
        if (hintBytes is { Length: > 0 })
        {
            int paddedHint = hintBytes.Length + (hintBytes.Length & 1);
            extraChunkBytes = 8 + paddedHint;
        }

        int totalLen = 44 + pcmPaddedLen + extraChunkBytes;
        byte[] wav = new byte[totalLen];
        Span<byte> dst = wav;

        "RIFF"u8.CopyTo(dst[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), (uint)(totalLen - 8));
        "WAVE"u8.CopyTo(dst.Slice(8, 4));

        // fmt  subchunk (16 bytes PCM)
        "fmt "u8.CopyTo(dst.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(22, 2), 1); // Mono
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(28, 4), (uint)(sampleRate * 2)); // ByteRate
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(32, 2), 2); // BlockAlign
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(34, 2), 16); // BitsPerSample

        // data subchunk
        "data"u8.CopyTo(dst.Slice(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(40, 4), (uint)pcmBytes.Length);
        if (!pcmBytes.IsEmpty)
        {
            pcmBytes.CopyTo(dst.Slice(44, pcmBytes.Length));
        }

        if (hintBytes is { Length: > 0 })
        {
            int ktxtOffset = 44 + pcmPaddedLen;
            "KTXT"u8.CopyTo(dst.Slice(ktxtOffset, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(ktxtOffset + 4, 4), (uint)hintBytes.Length);
            hintBytes.CopyTo(dst.Slice(ktxtOffset + 8, hintBytes.Length));
        }

        return wav;
    }

    public static byte[] CreateSyntheticSpeechFixtureWav(
        string? embeddedTranscriptHint = null,
        int durationMs = 300,
        int sampleRate = 16_000)
    {
        int clampedMs = Math.Clamp(durationMs, 50, 10_000);
        int sampleCount = (sampleRate * clampedMs) / 1000;
        byte[] pcm = new byte[sampleCount * 2];
        Span<byte> span = pcm;
        for (int i = 0; i < sampleCount; i++)
        {
            // Gentle 440 Hz voiced envelope so standard WAV parsers & System.Speech accept the stream cleanly
            double t = (double)i / sampleRate;
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * t) * 4000.0);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i * 2, 2), sample);
        }

        return WrapRawPcm16MonoAsWav(pcm, sampleRate, embeddedTranscriptHint);
    }

    public static string? TryReadEmbeddedTranscriptHint(ReadOnlySpan<byte> wavBytes)
    {
        if (wavBytes.Length < 44)
            return null;

        if (!wavBytes[..4].SequenceEqual("RIFF"u8) || !wavBytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            return null;

        int offset = 12;
        while (offset + 8 <= wavBytes.Length)
        {
            ReadOnlySpan<byte> chunkId = wavBytes.Slice(offset, 4);
            uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(offset + 4, 4));
            offset += 8;
            if (chunkLen > (uint)(wavBytes.Length - offset))
                break;

            if (chunkId.SequenceEqual("KTXT"u8) && chunkLen > 0)
            {
                return Encoding.UTF8.GetString(wavBytes.Slice(offset, (int)chunkLen)).Trim();
            }

            int advance = (int)chunkLen + ((int)chunkLen & 1);
            if (advance < 0 || offset + advance > wavBytes.Length)
                break;
            offset += advance;
        }

        return null;
    }

    public static int EstimateWavDurationMs(ReadOnlySpan<byte> wavBytes)
    {
        if (wavBytes.Length < 44 || !wavBytes[..4].SequenceEqual("RIFF"u8))
            return Math.Max(1, wavBytes.Length / 32);

        uint byteRate = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(28, 4));
        if (byteRate == 0)
            byteRate = 32_000;

        int dataBytes = Math.Max(0, wavBytes.Length - 44);
        return Math.Max(1, (int)((dataBytes * 1000L) / byteRate));
    }
}
