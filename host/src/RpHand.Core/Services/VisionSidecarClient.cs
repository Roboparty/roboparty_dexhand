using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace RpHand.Core.Services;

public sealed record VisionCameraInfo(int Index, string Name, string DeviceId = "");

public sealed record VisionTelemetry(
    double Fps,
    bool Detected,
    string Handedness,
    string? PinchFinger,
    double PinchStrength,
    int[] Positions,
    string Status,
    int NumHandsSeen);

/// <summary>
/// Clean C# TCP client &amp; lifecycle supervisor for <c>tools/vision_sidecar.py</c>.
/// Protocol:
///   - Startup stdout line 1: {"ready": true, "port": &lt;port&gt;}
///   - Host -&gt; Sidecar: newline-delimited UTF-8 JSON commands over 127.0.0.1:&lt;port&gt;
///   - Sidecar -&gt; Host: 5-byte binary frame [uint8 msg_type][uint32 BE length][payload]
///       msg_type = 0x01: UTF-8 JSON (cameras, telemetry, retarget, error, started, stopped, pong, bye)
///       msg_type = 0x02: JPEG preview frame bytes
/// On Windows, attaches the child process to a Win32 Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
/// so the sidecar can never outlive a crashed host.
/// </summary>
public sealed class VisionSidecarClient : IAsyncDisposable, IDisposable
{
    private const byte MsgTypeJson = 0x01;
    private const byte MsgTypeJpeg = 0x02;

    private readonly string _pythonExecutable;
    private readonly string _sidecarScriptPath;
    private readonly string? _modelPath;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Queue<string> _recentStderr = new();
    private readonly object _stderrLock = new();

    private Process? _process;
    private nint _jobHandle;
    private TcpClient? _tcpClient;
    private NetworkStream? _stream;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private TaskCompletionSource<IReadOnlyList<VisionCameraInfo>>? _pendingCamerasTcs;
    private TaskCompletionSource<bool>? _pendingPongTcs;
    private TaskCompletionSource<bool>? _pendingStoppedTcs;
    private TaskCompletionSource<bool>? _pendingByeTcs;
    private bool _disposed;

    public VisionSidecarClient(
        string? sidecarScriptPath = null,
        string? pythonExecutable = null,
        string? modelPath = null)
    {
        _sidecarScriptPath = sidecarScriptPath ?? ResolveDefaultSidecarPath();
        _pythonExecutable = string.IsNullOrWhiteSpace(pythonExecutable)
            ? ResolveDefaultPythonExecutable()
            : pythonExecutable;
        _modelPath = string.IsNullOrWhiteSpace(modelPath)
            ? ResolveDefaultModelPath()
            : modelPath;
    }

    public bool IsRunning => _process is { HasExited: false } && _tcpClient is { Connected: true };
    public int? Port { get; private set; }
    public string PythonExecutable => _pythonExecutable;

    public event EventHandler<IReadOnlyList<VisionCameraInfo>>? CamerasEnumerated;
    public event EventHandler<byte[]>? FrameReceived;
    public event EventHandler<VisionTelemetry>? TelemetryReceived;
    public event EventHandler<int[]>? PositionsRetargeted;
    public event EventHandler<string>? ErrorOccurred;

    public static string? ResolveDefaultModelPath()
    {
        string cand = Path.Combine(ResourceLoader.GetAssetsDir(), "models", "hand_landmarker.task");
        return File.Exists(cand) ? cand : null;
    }

    public static string ResolveDefaultPythonExecutable()
    {
        // 1. Explicit override via environment variable
        string? envPy = Environment.GetEnvironmentVariable("RPHAND_VISION_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy))
            return Path.GetFullPath(envPy);

        bool isWin = OperatingSystem.IsWindows();
        var comparer = isWin ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var candidates = new List<string>();

        void AddIfExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                string full = Path.GetFullPath(path);
                if (File.Exists(full) && seen.Add(full))
                    candidates.Add(full);
            }
            catch
            {
            }
        }

        string[] relSubpaths = isWin
            ?
            [
                Path.Combine("python", "python.exe"),
                Path.Combine(".venv", "Scripts", "python.exe"),
                Path.Combine("venv", "Scripts", "python.exe"),
                Path.Combine("host", ".venv", "Scripts", "python.exe"),
                Path.Combine("rphand_host_avalonia", ".venv", "Scripts", "python.exe"),
                Path.Combine("rphand_host", ".venv", "Scripts", "python.exe"),
                Path.Combine("rphand_host", "venv", "Scripts", "python.exe"),
            ]
            :
            [
                Path.Combine("python", "bin", "python3"),
                Path.Combine(".venv", "bin", "python3"),
                Path.Combine(".venv", "bin", "python"),
                Path.Combine("venv", "bin", "python3"),
                Path.Combine("host", ".venv", "bin", "python3"),
                Path.Combine("rphand_host_avalonia", ".venv", "bin", "python3"),
                Path.Combine("rphand_host", ".venv", "bin", "python3"),
            ];

        // 2. Walk up from AppContext.BaseDirectory and CurrentDirectory to find bundled or sibling venvs
        foreach (string startRoot in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(startRoot))
                continue;
            string? dir = startRoot;
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(dir); depth++)
            {
                foreach (string rel in relSubpaths)
                    AddIfExists(Path.Combine(dir, rel));
                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        // 3. Also inspect PATH interpreters (prefer ones that actually have mediapipe installed)
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            string[] exeNames = isWin ? ["python.exe", "python3.exe"] : ["python3", "python"];
            foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = entry.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed) || !Directory.Exists(trimmed))
                    continue;
                // Skip Windows Store AppExecutionAlias stub (WindowsApps\python.exe)
                if (isWin && trimmed.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (string exe in exeNames)
                    AddIfExists(Path.Combine(trimmed, exe));
            }
        }

        // Prefer the first Python environment with both mediapipe and cv2 installed
        foreach (string cand in candidates)
        {
            if (HasVisionDependencies(cand))
                return cand;
        }

        // Fallback to first discovered virtual-env or local python, else system command
        if (candidates.Count > 0)
            return candidates[0];

        return isWin ? "python" : "python3";
    }

    public static bool HasVisionDependencies(string pythonExecutablePath)
    {
        try
        {
            string? exeDir = Path.GetDirectoryName(Path.GetFullPath(pythonExecutablePath));
            if (string.IsNullOrEmpty(exeDir))
                return false;

            string leaf = Path.GetFileName(exeDir);
            string envRoot = (leaf.Equals("Scripts", StringComparison.OrdinalIgnoreCase) ||
                              leaf.Equals("bin", StringComparison.OrdinalIgnoreCase))
                ? (Directory.GetParent(exeDir)?.FullName ?? exeDir)
                : exeDir;

            var siteDirs = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                string winSite = Path.Combine(envRoot, "Lib", "site-packages");
                if (Directory.Exists(winSite))
                    siteDirs.Add(winSite);
            }
            else
            {
                string libDir = Path.Combine(envRoot, "lib");
                if (Directory.Exists(libDir))
                {
                    foreach (string pyDir in Directory.GetDirectories(libDir, "python*"))
                    {
                        string sp = Path.Combine(pyDir, "site-packages");
                        if (Directory.Exists(sp))
                            siteDirs.Add(sp);
                        string dp = Path.Combine(pyDir, "dist-packages");
                        if (Directory.Exists(dp))
                            siteDirs.Add(dp);
                    }
                    string sysDp = Path.Combine(libDir, "python3", "dist-packages");
                    if (Directory.Exists(sysDp) && !siteDirs.Contains(sysDp))
                        siteDirs.Add(sysDp);
                }
            }

            string bundledDeps = Path.Combine(AppContext.BaseDirectory, "tools", "vision_deps");
            if (Directory.Exists(bundledDeps) && !siteDirs.Contains(bundledDeps))
                siteDirs.Add(bundledDeps);

            bool hasMp = false;
            bool hasCv2 = false;
            foreach (string sp in siteDirs)
            {
                if (!hasMp && Directory.Exists(Path.Combine(sp, "mediapipe")))
                    hasMp = true;
                if (!hasCv2 && (Directory.Exists(Path.Combine(sp, "cv2")) ||
                                File.Exists(Path.Combine(sp, "cv2.pyd")) ||
                                Directory.GetFiles(sp, "cv2*.so").Length > 0))
                    hasCv2 = true;
                if (hasMp && hasCv2)
                    return true;
            }
        }
        catch
        {
        }
        return false;
    }

    public static string ResolveDefaultSidecarPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string cwd = Directory.GetCurrentDirectory();
        string[] candidates =
        [
            Path.Combine(baseDir, "tools", "vision_sidecar.py"),
            Path.Combine(cwd, "tools", "vision_sidecar.py"),
            Path.Combine(cwd, "host", "tools", "vision_sidecar.py"),
            Path.Combine(cwd, "rphand_host_avalonia", "tools", "vision_sidecar.py"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "tools", "vision_sidecar.py")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "tools", "vision_sidecar.py")),
        ];
        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return c;
        }
        return candidates[0];
    }

    public async Task<bool> StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning)
            return true;

        if (!File.Exists(_sidecarScriptPath))
        {
            ErrorOccurred?.Invoke(this, $"Vision sidecar script not found: {_sidecarScriptPath}");
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = _pythonExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(_sidecarScriptPath);
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        if (!string.IsNullOrEmpty(_modelPath))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(_modelPath);
        }

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.Start();
        _process = proc;

        if (OperatingSystem.IsWindows())
            TryAttachToKillOnCloseJob(proc);

        lock (_stderrLock)
            _recentStderr.Clear();

        // Drain stderr asynchronously so child buffer never blocks and preserve recent error lines
        _ = Task.Run(async () =>
        {
            try
            {
                string? errLine;
                while ((errLine = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (string.IsNullOrWhiteSpace(errLine))
                        continue;
                    lock (_stderrLock)
                    {
                        if (_recentStderr.Count >= 12)
                            _recentStderr.Dequeue();
                        _recentStderr.Enqueue(errLine.Trim());
                    }
                }
            }
            catch { }
        });

        using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyTimeout.CancelAfter(TimeSpan.FromSeconds(10));

        string? readyLine = await proc.StandardOutput.ReadLineAsync(readyTimeout.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(readyLine))
        {
            await Task.Delay(50).ConfigureAwait(false);
            string stderrTail;
            lock (_stderrLock)
                stderrTail = string.Join(" | ", _recentStderr);
            await StopAsync().ConfigureAwait(false);
            string detail = string.IsNullOrEmpty(stderrTail)
                ? $"Vision sidecar exited before emitting readiness handshake (python={_pythonExecutable})."
                : $"Vision sidecar failed (python={_pythonExecutable}): {stderrTail}";
            ErrorOccurred?.Invoke(this, detail);
            return false;
        }

        int port;
        try
        {
            using var doc = JsonDocument.Parse(readyLine);
            if (!doc.RootElement.TryGetProperty("ready", out var rEl) || !rEl.GetBoolean() ||
                !doc.RootElement.TryGetProperty("port", out var pEl))
            {
                throw new InvalidDataException($"Unexpected readiness line: {readyLine}");
            }
            port = pEl.GetInt32();
        }
        catch (Exception exc)
        {
            await StopAsync().ConfigureAwait(false);
            ErrorOccurred?.Invoke(this, $"Failed to parse sidecar handshake: {exc.Message}");
            return false;
        }

        Port = port;
        var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync("127.0.0.1", port, readyTimeout.Token).ConfigureAwait(false);
        _tcpClient = tcp;
        _stream = tcp.GetStream();

        _readerCts = new CancellationTokenSource();
        _readerTask = Task.Run(() => ReadLoopAsync(_stream, _readerCts.Token));
        return true;
    }

    public async Task<bool> PingAsync(int timeoutMs = 2000, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPongTcs = tcs;
        await SendCommandAsync(new { cmd = "ping" }, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        using var reg = timeout.Token.Register(() => tcs.TrySetResult(false));
        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<VisionCameraInfo>> EnumerateCamerasAsync(int timeoutMs = 5000, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<VisionCameraInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCamerasTcs = tcs;
        await SendCommandAsync(new { cmd = "enumerate_cameras" }, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        using var reg = timeout.Token.Register(() => tcs.TrySetResult([]));
        return await tcs.Task.ConfigureAwait(false);
    }

    public Task StartTrackingAsync(
        int cameraIndex = 0,
        string targetDirection = "Right",
        bool mirror = true,
        string preset = "balanced",
        CancellationToken ct = default)
    {
        return SendCommandAsync(new
        {
            cmd = "start",
            camera_index = cameraIndex,
            target_direction = targetDirection,
            mirror,
            preset,
        }, ct);
    }

    public Task UpdateTrackingAsync(
        string? targetDirection = null,
        bool? mirror = null,
        string? preset = null,
        CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?> { ["cmd"] = "update" };
        if (targetDirection is not null) payload["target_direction"] = targetDirection;
        if (mirror.HasValue) payload["mirror"] = mirror.Value;
        if (preset is not null) payload["preset"] = preset;
        return SendCommandAsync(payload, ct);
    }

    public async Task StopTrackingAsync(int timeoutMs = 1500, CancellationToken ct = default)
    {
        if (!IsRunning) return;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingStoppedTcs = tcs;
        await SendCommandAsync(new { cmd = "stop" }, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        using var reg = timeout.Token.Register(() => tcs.TrySetResult(false));
        await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Fast, clean shutdown (&lt;50ms typical because sidecar calls os._exit(0) after releasing camera).
    /// </summary>
    public async Task StopAsync()
    {
        if (_tcpClient is { Connected: true } && _stream is not null)
        {
            try
            {
                var byeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingByeTcs = byeTcs;
                using var sendCts = new CancellationTokenSource(30);
                await SendCommandAsync(new { cmd = "shutdown" }, sendCts.Token).ConfigureAwait(false);
                using var waitCts = new CancellationTokenSource(35);
                using var reg = waitCts.Token.Register(() => byeTcs.TrySetResult(false));
                await byeTcs.Task.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var rCts = Interlocked.Exchange(ref _readerCts, null);
        if (rCts is not null)
        {
            rCts.Cancel();
            rCts.Dispose();
        }

        try { _stream?.Dispose(); } catch { }
        try { _tcpClient?.Dispose(); } catch { }
        _stream = null;
        _tcpClient = null;
        Port = null;

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    if (!_process.WaitForExit(35))
                        _process.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        ReleaseJobHandle();
    }

    private async Task SendCommandAsync(object command, CancellationToken ct)
    {
        if (_stream is null)
            throw new InvalidOperationException("Vision sidecar TCP stream is not connected.");
        byte[] raw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command) + "\n");
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(raw, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] header = new byte[5];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
                    break;
                byte msgType = header[0];
                uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
                if (payloadLen > 32 * 1024 * 1024)
                {
                    ErrorOccurred?.Invoke(this, $"Sidecar frame exceeded 32 MB safety limit ({payloadLen} bytes).");
                    break;
                }

                byte[] payload = new byte[payloadLen];
                if (payloadLen > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
                    break;

                if (msgType == MsgTypeJpeg)
                {
                    FrameReceived?.Invoke(this, payload);
                }
                else if (msgType == MsgTypeJson)
                {
                    HandleJsonMessage(payload);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exc)
        {
            if (!ct.IsCancellationRequested)
                ErrorOccurred?.Invoke(this, $"Vision sidecar connection error: {exc.Message}");
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
                return false;
            offset += n;
        }
        return true;
    }

    private void HandleJsonMessage(byte[] utf8Payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Payload);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";

            switch (type)
            {
                case "pong":
                    _pendingPongTcs?.TrySetResult(true);
                    break;
                case "stopped":
                    _pendingStoppedTcs?.TrySetResult(true);
                    break;
                case "bye":
                    _pendingByeTcs?.TrySetResult(true);
                    break;
                case "cameras":
                {
                    var list = new List<VisionCameraInfo>();
                    if (root.TryGetProperty("cameras", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in arr.EnumerateArray())
                        {
                            int idx = c.TryGetProperty("index", out var iEl) ? iEl.GetInt32() : 0;
                            string name = c.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? $"Camera {idx}") : $"Camera {idx}";
                            string devId = c.TryGetProperty("device_id", out var dEl) ? (dEl.GetString() ?? "") : "";
                            list.Add(new VisionCameraInfo(idx, name, devId));
                        }
                    }
                    _pendingCamerasTcs?.TrySetResult(list);
                    CamerasEnumerated?.Invoke(this, list);
                    break;
                }
                case "retarget":
                {
                    if (root.TryGetProperty("positions", out var posEl) && posEl.ValueKind == JsonValueKind.Array)
                    {
                        var pos = new int[6];
                        int i = 0;
                        foreach (var v in posEl.EnumerateArray())
                        {
                            if (i >= 6) break;
                            pos[i++] = v.GetInt32();
                        }
                        if (i == 6)
                            PositionsRetargeted?.Invoke(this, pos);
                    }
                    break;
                }
                case "telemetry":
                {
                    var pos = new int[6];
                    if (root.TryGetProperty("positions", out var posEl) && posEl.ValueKind == JsonValueKind.Array)
                    {
                        int i = 0;
                        foreach (var v in posEl.EnumerateArray())
                        {
                            if (i >= 6) break;
                            pos[i++] = v.GetInt32();
                        }
                    }
                    var tel = new VisionTelemetry(
                        Fps: root.TryGetProperty("fps", out var fEl) ? fEl.GetDouble() : 0.0,
                        Detected: root.TryGetProperty("detected", out var detEl) && detEl.GetBoolean(),
                        Handedness: root.TryGetProperty("handedness", out var hEl) ? (hEl.GetString() ?? "") : "",
                        PinchFinger: root.TryGetProperty("pinch_finger", out var pfEl) && pfEl.ValueKind == JsonValueKind.String ? pfEl.GetString() : null,
                        PinchStrength: root.TryGetProperty("pinch_strength", out var psEl) ? psEl.GetDouble() : 0.0,
                        Positions: pos,
                        Status: root.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "",
                        NumHandsSeen: root.TryGetProperty("num_hands_seen", out var nhEl) ? nhEl.GetInt32() : 0);
                    TelemetryReceived?.Invoke(this, tel);
                    break;
                }
                case "error":
                {
                    string msg = root.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? "Unknown sidecar error") : "Unknown sidecar error";
                    ErrorOccurred?.Invoke(this, msg);
                    break;
                }
            }
        }
        catch (Exception exc)
        {
            ErrorOccurred?.Invoke(this, $"Malformed sidecar JSON: {exc.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Win32 Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE)
    // ------------------------------------------------------------------
    private void TryAttachToKillOnCloseJob(Process proc)
    {
        try
        {
            nint job = Win32JobNative.CreateJobObjectW(nint.Zero, nint.Zero);
            if (job == nint.Zero)
                return;

            var info = new Win32JobNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new Win32JobNative.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = Win32JobNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                },
            };
            int len = Marshal.SizeOf<Win32JobNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            nint ptr = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (Win32JobNative.SetInformationJobObject(job, Win32JobNative.JobObjectExtendedLimitInformation, ptr, (uint)len) &&
                    Win32JobNative.AssignProcessToJobObject(job, proc.Handle))
                {
                    _jobHandle = job;
                    return;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            Win32JobNative.CloseHandle(job);
        }
        catch
        {
        }
    }

    private void ReleaseJobHandle()
    {
        if (_jobHandle != nint.Zero)
        {
            try { Win32JobNative.CloseHandle(_jobHandle); } catch { }
            _jobHandle = nint.Zero;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
        _sendLock.Dispose();
    }

    private static class Win32JobNative
    {
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint CreateJobObjectW(nint lpJobAttributes, nint lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(nint hJob, int infoClass, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(nint hObject);
    }
}
