using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows;

[assembly: AssemblyProduct("WINtp")]
[assembly: AssemblyVersion("2.5.0.0")]
[assembly: AssemblyFileVersion("2.5.0.0")]
[assembly: AssemblyTitle("A Simple NTP Client")]
[assembly: AssemblyCopyright("Copyright (C) 2026 lalaki.cn")]

public class WINtp(WINtp.WINtpServiceConfig serviceConfig, int netTimeout) : System.ServiceProcess.ServiceBase
{
    public const int ProgressiveDelay = 800;
    private const int ProgressiveTimeout = 30000;
    public const int NtpRequestType = 0;
    public const int HttpRequestType = 1;
#pragma warning disable SA1310 // Field names should not contain underscore
    private const string SE_SYSTEMTIME_NAME = "SeSystemtimePrivilege";
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
#pragma warning restore SA1310 // Field names should not contain underscore
    private static readonly string[] ServiceParamsArray = ["-k", "/k"];
    private static readonly string[] NormalParamsArray = ["-d", "/d"];
    private static readonly TimeSpan MaximumTimeDeviation = TimeSpan.FromDays(1);
    private static readonly DateTime TimeOf1900 = new(1900, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Assembly Wintp = typeof(WINtp).Assembly;
    private static readonly string ConfigPath = $"{Wintp.Location}.json";
    private static bool permissionIsGranted = false;
    private readonly object serviceLock = new();
    private readonly object timeUpdateLock = new();
    private readonly HashSet<(string Host, bool IsNtp)> activeRequests = [];
    private CancellationTokenSource? serviceCancellation;

    private enum WINtpError
    {
        NetworkConnection = -3,
        Timeout,
        TimeUpdate,
    }

    private enum ProgressiveResult
    {
        Completed,
        Unavailable,
        TimedOut,
        RestoreFailed,
    }

    private enum TOKEN_INFORMATION_CLASS
    {
        TokenUser = 1,
        TokenGroups,
        TokenPrivileges,
    }

    public static void Main(string[]? args)
    {
        WINtpServiceConfig? pConfig = null;
        using (FileStream json = new(ConfigPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            DataContractJsonSerializer serializer = new(typeof(WINtpServiceConfig), new DataContractJsonSerializerSettings() { UseSimpleDictionaryFormat = true });
            if (json.Length > 0)
            {
                try
                {
                    if (serializer.ReadObject(json) is WINtpServiceConfig config)
                    {
                        pConfig = config;
                    }
                }
                catch
                {
                    Console.WriteLine("E: JSON Serialization Failed!");
                }
            }

            if (pConfig == null)
            {
                pConfig = new()
                {
                    SyncMode = 0,
                    Offset = 0,
                    DeviationOffset = 0,
                    Agreement = 0,
                    Timeout = 30000,
                    NetworkTimeout = 5000,
                    Delay = 3600,
                    UseSsl = false,
                    Verbose = false,
                    UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36 Edg/144.0.0.0",
                    Hosts = new() { ["ntp.tencent.com"] = new(0, 0, true), ["ntp.aliyun.com"] = new(0, 0, true), ["time.cloudflare.com"] = new(0, 0, true), ["time.asia.apple.com"] = new(0, 0, true), ["rhel.pool.ntp.org"] = new(0, 0, true), ["www.baidu.com"] = new(1, 1, true), ["www.qq.com"] = new(1, 1, true), ["www.163.com"] = new(1, 1, true), },
                };
                json.SetLength(0);
                serializer.WriteObject(json, pConfig);
            }
        }

        int networkTimeout = pConfig.NetworkTimeout < 1 ? 5000 : (int)Math.Min(int.MaxValue, pConfig.NetworkTimeout);
        using WINtp ntp = new(pConfig, networkTimeout);
        var userStarted = false;
        if (args is string[] argments && argments.Length > 0)
        {
            if (ServiceParamsArray.Contains(argments.LastOrDefault(), StringComparer.OrdinalIgnoreCase))
            {
                Run(ntp);
            }
            else if (NormalParamsArray.Contains(argments.LastOrDefault(), StringComparer.OrdinalIgnoreCase))
            {
                if (!ntp.SynchronizeAsync(CancellationToken.None).GetAwaiter().GetResult())
                {
                    Environment.ExitCode = 1;
                }
            }
            else
            {
                userStarted = true;
            }
        }
        else
        {
            userStarted = true;
        }

        if (userStarted)
        {
            if (pConfig.Verbose && AllocConsole())
            {
                var asmName = Wintp.GetName();
                Console.Title = $"{asmName.Name} Logcat - Version: {asmName.Version}";
            }

            using CancellationTokenSource cancellation = new();
            var sync = Task.Run(() => ntp.SynchronizeAsync(cancellation.Token));
            try
            {
                ntp.ShowWindow();
            }
            finally
            {
                cancellation.Cancel();
                sync.GetAwaiter().GetResult();
            }
        }
    }

    public WINtpServiceConfig GetConfig()
    {
        return serviceConfig;
    }

    public void SaveConfig()
    {
        DataContractJsonSerializer serializer = new(typeof(WINtpServiceConfig), new DataContractJsonSerializerSettings() { UseSimpleDictionaryFormat = true });
        var bakConfig = $"{ConfigPath}.bak";
        if (File.Exists(bakConfig))
        {
            File.Delete(bakConfig);
        }

        if (File.Exists(ConfigPath) && !File.Exists(bakConfig))
        {
            File.Move(ConfigPath, bakConfig);
        }

        using var json = File.Create(ConfigPath);
        serializer.WriteObject(json, serviceConfig);
        Verbose("SaveConfig");
    }

    protected override void OnStart(string[]? args)
    {
        base.OnStart(args);
        lock (this.serviceLock)
        {
            CancellationTokenSource cancellation = new();
            this.serviceCancellation = cancellation;
            LogPrintln("INFO: WINtp Service Started", 0);
            _ = Task.Run(() => this.RunServiceAsync(cancellation));
        }
    }

    protected override void OnStop()
    {
        lock (this.serviceLock)
        {
            this.serviceCancellation?.Cancel();
            this.serviceCancellation = null;
        }

        lock (this.timeUpdateLock)
        {
            LogPrintln("INFO: WINtp Service Stopped", 0);
        }

        base.OnStop();
    }

    private async Task RunServiceAsync(CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        Task<bool>? round = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (serviceConfig.Delay <= 0)
            {
                await this.SynchronizeAsync(token).ConfigureAwait(false);
                await Task.Delay(3000, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                this.Stop();
                return;
            }

            var interval = (long)decimal.Ceiling(Math.Min(int.MaxValue, serviceConfig.Delay) * 1000);
            var clock = Stopwatch.StartNew();
            var nextTick = interval;
            round = Task.Run(() => this.SynchronizeAsync(token));
            while (true)
            {
                long remaining;
                while ((remaining = nextTick - clock.ElapsedMilliseconds) > 0)
                {
                    await Task.Delay((int)Math.Min(int.MaxValue, remaining), token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                if (round.IsCompleted)
                {
                    await round.ConfigureAwait(false);
                    round = Task.Run(() => this.SynchronizeAsync(token));
                }
                else
                {
                    LogPrintln("INFO: TimeSync tick skipped; the previous round is still running.", 0);
                }

                // 保持启动时的时间基准；已经错过的触发点不补跑。
                nextTick = (clock.ElapsedMilliseconds / interval + 1) * interval;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            LogPrintln($"Service synchronization stopped unexpectedly: {e.Message}", WINtpError.TimeUpdate);
            this.ExitCode = 1;
            this.Stop();
        }
        finally
        {
            // 避免在停止线程的取消回调中释放取消源。
            await Task.Yield();
            if (round != null)
            {
                await round.ConfigureAwait(false);
            }

            lock (this.serviceLock)
            {
                if (this.serviceCancellation == cancellation)
                {
                    this.serviceCancellation = null;
                }

                cancellation.Dispose();
            }
        }
    }

    private static bool RequestPermission()
    {
        if (!permissionIsGranted && OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr hToken) && LookupPrivilegeValue(IntPtr.Zero, new(SE_SYSTEMTIME_NAME), out LUID luid))
        {
            _ = GetTokenInformation(hToken, TOKEN_INFORMATION_CLASS.TokenPrivileges, IntPtr.Zero, 0, out uint returnLength);
            if (returnLength > 0)
            {
                var pTokenPrivs = Marshal.AllocHGlobal((int)returnLength);
                if (GetTokenInformation(hToken, TOKEN_INFORMATION_CLASS.TokenPrivileges, pTokenPrivs, returnLength, out _))
                {
                    var tp = Marshal.PtrToStructure<TOKEN_PRIVILEGES>(pTokenPrivs);
                    var item = pTokenPrivs + sizeof(uint);
                    int itemSize = Marshal.SizeOf<LUID_AND_ATTRIBUTES>();
                    for (int i = 0; i < tp.PrivilegeCount; i++)
                    {
                        var privilege = Marshal.PtrToStructure<LUID_AND_ATTRIBUTES>(item);
                        var outLuid = privilege.Luid;
                        uint cchName = 100;
                        StringBuilder name = new((int)cchName);
                        if (luid.LowPart == outLuid.LowPart && luid.HighPart == outLuid.HighPart && LookupPrivilegeName(IntPtr.Zero, ref outLuid, name, ref cchName))
                        {
                            permissionIsGranted = (privilege.Attributes & SE_PRIVILEGE_ENABLED) != 0;
                            if (!permissionIsGranted)
                            {
                                tp = new() { PrivilegeCount = 1, Privileges = [new() { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED }] };
                                permissionIsGranted = AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                                Console.WriteLine($"I: PermissionIsGranted: {SE_SYSTEMTIME_NAME}");
                            }

                            break;
                        }

                        item += itemSize;
                    }
                }

                Marshal.FreeHGlobal(pTokenPrivs);
            }

            _ = CloseHandle(hToken);
        }
        else if (permissionIsGranted)
        {
            Console.WriteLine("I: PermissionIsGranted: Skip");
        }

        return permissionIsGranted;
    }

    private static ProgressiveResult SetSystemTimeUnstable(DateTime target, CancellationToken token)
    {
        if (!RequestPermission() || !GetSystemTimeAdjustmentPrecise(out var original, out var increment, out var disabled))
        {
            return ProgressiveResult.Unavailable;
        }

        return AdjustClock(target, token,
            speedUp => SetSystemTimeAdjustmentPrecise(GetProgressiveIncrement(increment, speedUp), false),
            () => SetSystemTimeAdjustmentPrecise(original, disabled));
    }

    private static ProgressiveResult SetSystemTimeLegacy(DateTime target, CancellationToken token)
    {
        if (!RequestPermission() || !GetSystemTimeAdjustment(out var original, out var increment, out var disabled))
        {
            return ProgressiveResult.Unavailable;
        }

        return AdjustClock(target, token,
            speedUp => SetSystemTimeAdjustment((uint)Math.Min(uint.MaxValue, GetProgressiveIncrement(increment, speedUp)), false),
            () => SetSystemTimeAdjustment(original, disabled));
    }

    private static ulong GetProgressiveIncrement(ulong increment, bool speedUp)
    {
        var change = increment / 2;
        return speedUp ? increment + Math.Min(change, ulong.MaxValue - increment) : increment - change;
    }

    private static ProgressiveResult AdjustClock(DateTime target, CancellationToken token, Func<bool, bool> setRate, Func<bool> restore)
    {
        var clock = Stopwatch.StartNew();
        bool restored;
        ProgressiveResult result;
        token.ThrowIfCancellationRequested();

        var offset = target - DateTime.UtcNow;
        if (offset == TimeSpan.Zero)
        {
            return ProgressiveResult.Completed;
        }

        bool speedUp = offset > TimeSpan.Zero;
        if (!setRate(speedUp))
        {
            return ProgressiveResult.Unavailable;
        }

        try
        {
            while (true)
            {
                var elapsed = clock.Elapsed;
                var remaining = (target - DateTime.UtcNow + elapsed).TotalMilliseconds;
                var distance = speedUp ? remaining : -remaining;
                if (distance <= 0 || token.IsCancellationRequested)
                {
                    result = ProgressiveResult.Completed;
                    break;
                }

                int budget = ProgressiveTimeout - (int)elapsed.TotalMilliseconds;
                if (budget <= 0)
                {
                    result = ProgressiveResult.TimedOut;
                    break;
                }

                token.WaitHandle.WaitOne((int)Math.Min(Math.Min(ProgressiveDelay, budget), Math.Ceiling(distance * 2)));
            }
        }
        finally
        {
            restored = restore();
        }

        return restored ? result : ProgressiveResult.RestoreFailed;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    // stackoverflow.com/a/20847931/28134812
    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetSystemTime(ref SystemTime st);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetSystemTimeAdjustment(out uint lpTimeAdjustment, out uint lpTimeIncrement, out bool lpTimeAdjustmentDisabled);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetSystemTimeAdjustment(uint dwTimeAdjustment, bool bTimeAdjustmentDisabled);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernelbase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetSystemTimeAdjustmentPrecise(out ulong lpTimeAdjustment, out ulong lpTimeIncrement, out bool lpTimeAdjustmentDisabled);

    [DllImport("kernelbase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetSystemTimeAdjustmentPrecise(ulong dwTimeAdjustment, bool bTimeAdjustmentDisabled);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool LookupPrivilegeValue(IntPtr lpSystemName, StringBuilder lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool LookupPrivilegeName(IntPtr lpSystemName, ref LUID lpLuid, StringBuilder lpName, ref uint cchName);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
#pragma warning disable SA1313 // Parameter names should begin with lower-case letter
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetTokenInformation(IntPtr TokenHandle, TOKEN_INFORMATION_CLASS TokenInformationClass, IntPtr TokenInformation, uint TokenInformationLength, out uint ReturnLength);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);
#pragma warning restore SA1313 // Parameter names should begin with lower-case letter

    private void ShowWindow()
    {
        var t = Thread.CurrentThread;
        t.SetApartmentState(ApartmentState.Unknown);
        t.SetApartmentState(ApartmentState.STA);
        new Application().Run(new WINtpMainWindow(this, Wintp));
    }

    private DateTime GetNtpTime(string ntpServerUrl, int timeout, CancellationToken token)
    {
        var address = Dns.GetHostAddresses(ntpServerUrl).FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork);
        token.ThrowIfCancellationRequested();
        if (address == null)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var data = new byte[48];
        data[0] = 0x1B;
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            SendTimeout = timeout,
            ReceiveTimeout = timeout,
        };
        using var registration = token.Register(udp.Dispose);
        var now = DateTime.UtcNow;
        long ticks = (now - TimeOf1900).Ticks;
        var seconds = (uint)(ticks / TimeSpan.TicksPerSecond);
        var fraction = ((ulong)(ticks % TimeSpan.TicksPerSecond) << 32) / TimeSpan.TicksPerSecond;
        ulong requestTimestamp = ((ulong)seconds << 32) | fraction;
        BitConverter.GetBytes(IPAddress.HostToNetworkOrder((long)requestTimestamp)).CopyTo(data, 40);
        udp.Connect(new IPEndPoint(address, 123));
        udp.Send(data);
        return ParseNtpResponse(data, udp.Receive(data), requestTimestamp, now);
    }

    private static DateTime ParseNtpResponse(byte[] data, int length, ulong requestTimestamp, DateTime reference)
    {
        if (length < 48 || (data[0] & 7) != 4 || (data[0] >> 6) == 3 || ((data[0] >> 3) & 7) is not (3 or 4) ||
            data[1] is 0 or >= 16 || (ulong)IPAddress.NetworkToHostOrder(BitConverter.ToInt64(data, 24)) != requestTimestamp)
        {
            throw new FormatException("Invalid or unrelated NTP response.");
        }

        ulong timestamp = (ulong)IPAddress.NetworkToHostOrder(BitConverter.ToInt64(data, 40));
        if (timestamp == 0)
        {
            throw new FormatException("NTP response has no transmit timestamp.");
        }

        // 选择最接近本机日期的 NTP 纪元，避免 2036 年秒字段回绕。
        long referenceSeconds = (reference - TimeOf1900).Ticks / TimeSpan.TicksPerSecond;
        long seconds = referenceSeconds + unchecked((int)((uint)(timestamp >> 32) - (uint)referenceSeconds));
        long fractionalTicks = (long)(((ulong)(uint)timestamp * TimeSpan.TicksPerSecond) >> 32);
        return TimeOf1900.AddTicks((seconds * TimeSpan.TicksPerSecond) + fractionalTicks);
    }

    private DateTime GetHttpTime(string url, int timeout, CancellationToken token)
    {
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            url = $"{(serviceConfig.UseSsl ? "https://" : "http://")}{url}";
        }

        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "HEAD";
        req.UserAgent = serviceConfig.UserAgent;
        req.Timeout = timeout;
        req.ReadWriteTimeout = timeout;
        req.ContinueTimeout = timeout;
        using var registration = token.Register(req.Abort);
        using var response = (HttpWebResponse)req.GetResponse();
        return ParseHttpDate(response.Headers["Date"]);
    }

    private static DateTime ParseHttpDate(string? header)
    {
        if (!DateTimeOffset.TryParseExact(header, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
        {
            throw new FormatException("HTTP response has a missing or invalid Date header.");
        }

        return time.UtcDateTime;
    }

    private static void ValidateTimeDeviation(DateTime time, DateTime reference)
    {
        if ((time - reference).Duration() > MaximumTimeDeviation)
        {
            throw new FormatException("Network time differs from the local UTC clock by more than 24 hours.");
        }
    }

    private void LogPrintln(string errorMsg, object errorCode)
    {
        if (serviceConfig.Verbose)
        {
            try
            {
                var len = errorMsg.Length;
                if (len > 50)
                {
                    len = 50;
                }

                using EventLog log = new("Application", ".", errorMsg.Substring(0, len - 1));
                log.WriteEntry($"程序路径: {Wintp.Location}\r\n代码: {errorCode}\r\n完整信息: {errorMsg}, 可在 https://wintp.sourceforge.io/ 获取帮助。", EventLogEntryType.Error);
            }
            catch (Exception e)
            {
                Console.WriteLine("E: EventLog Write Failed!" + e.Message);
            }
        }
    }

    private void Verbose(string msg)
    {
        if (serviceConfig.Verbose)
        {
            Console.WriteLine(msg);
        }
    }

    private Task<DateTime?>? StartNetworkAttempt(string host, bool isNtp, int timeout, CancellationToken roundToken)
    {
        lock (this.activeRequests)
        {
            // DNS 可能无法立即取消；请求真正退出前不为同一服务器再启动一个。
            if (!this.activeRequests.Add((host, isNtp)))
            {
                return null;
            }
        }

        var attempt = CancellationTokenSource.CreateLinkedTokenSource(roundToken);
        attempt.CancelAfter(timeout);
        return Task.Run<DateTime?>(() =>
        {
            using (attempt)
            {
                var token = attempt.Token;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var time = isNtp ? this.GetNtpTime(host, timeout, token) : this.GetHttpTime(host, timeout, token);
                    ValidateTimeDeviation(time.AddMilliseconds(serviceConfig.Offset * 1000), DateTime.UtcNow);
                    return token.IsCancellationRequested ? null : time;
                }
                catch (Exception e)
                {
                    if (!token.IsCancellationRequested)
                    {
                        LogPrintln($"Unable to read time from {host}: {e.Message}", WINtpError.NetworkConnection);
                    }

                    return null;
                }
                finally
                {
                    lock (this.activeRequests)
                    {
                        this.activeRequests.Remove((host, isNtp));
                    }
                }
            }
        });
    }

    private async Task<DateTime?> ReadServerTimeAsync(string host, bool isNtp, Stopwatch clock, int roundTimeout, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var remaining = roundTimeout - clock.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    break;
                }

                int timeout = (int)Math.Min(netTimeout, remaining);
                long deadline = clock.ElapsedMilliseconds + timeout;
                var attempt = this.StartNetworkAttempt(host, isNtp, timeout, token);
                if (attempt != null && await Task.WhenAny(attempt, Task.Delay(timeout, token)).ConfigureAwait(false) == attempt &&
                    await attempt.ConfigureAwait(false) is DateTime time && !token.IsCancellationRequested && clock.ElapsedMilliseconds < deadline)
                {
                    return time;
                }

                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return null;
    }

    private bool ApplyNetworkTime(DateTime time, CancellationToken token)
    {
        lock (this.timeUpdateLock)
        {
            token.ThrowIfCancellationRequested();
            var t = time.AddMilliseconds(serviceConfig.Offset * 1000);
            var localPCTime = DateTime.UtcNow;
            var deviation = Math.Abs((t - localPCTime).TotalMilliseconds);
            if (deviation < serviceConfig.DeviationOffset * 1000)
            {
                LogPrintln($"INFO: TimeSync skipped; deviation {deviation:F0} ms is within tolerance.", 0);
                return true;
            }

            var syncMode = serviceConfig.SyncMode;
            var progressive = ProgressiveResult.Unavailable;
            if (syncMode == 2)
            {
                try
                {
                    progressive = SetSystemTimeUnstable(t, token);
                }
                catch (EntryPointNotFoundException)
                {
                    Verbose("E: SetSystemTimeUnstable Not Supported!");
                }

                if (progressive is ProgressiveResult.Completed or ProgressiveResult.Unavailable)
                {
                    token.ThrowIfCancellationRequested();
                    bool supported = progressive == ProgressiveResult.Completed;
                    if (serviceConfig.HighPrecisionSupported != supported)
                    {
                        serviceConfig.HighPrecisionSupported = supported;
                        SaveConfig();
                    }
                }
            }

            if (syncMode == 3 || (syncMode == 2 && progressive == ProgressiveResult.Unavailable))
            {
                progressive = SetSystemTimeLegacy(t, token);
            }

            if (progressive is ProgressiveResult.TimedOut or ProgressiveResult.RestoreFailed)
            {
                LogPrintln(progressive == ProgressiveResult.TimedOut
                    ? "Progressive time synchronization timed out; previous clock adjustment restored."
                    : "Failed to restore the previous clock adjustment.", WINtpError.TimeUpdate);
                return false;
            }

            token.ThrowIfCancellationRequested();
            var adjusted = progressive == ProgressiveResult.Completed;
            if (!adjusted && syncMode == 1 && RequestPermission())
            {
                SystemTime st = new()
                {
                    Year = (ushort)t.Year,
                    Month = (ushort)t.Month,
                    Day = (ushort)t.Day,
                    Hour = (ushort)t.Hour,
                    Minute = (ushort)t.Minute,
                    Second = (ushort)t.Second,
                    Millisecond = (ushort)t.Millisecond,
                };
                adjusted = SetSystemTime(ref st);
            }

            if (adjusted)
            {
                LogPrintln($"INFO: [{DateTime.Now}] TimeSync Success", 0);
            }
            else
            {
                LogPrintln(syncMode is 2 or 3 ? "Progressive time adjustment is unavailable; system time was not stepped." : "Failed to set system time.", WINtpError.TimeUpdate);
            }

            return adjusted;
        }
    }

    private async Task<bool> SynchronizeAsync(CancellationToken token)
    {
        try
        {
            lock (this.timeUpdateLock)
            {
                token.ThrowIfCancellationRequested();
                this.ApplyTimeServiceConfig();
            }

            if (serviceConfig.SyncMode is < 1 or > 3)
            {
                LogPrintln("INFO: TimeSync skipped; synchronization is disabled.", 0);
                return true;
            }

            var hosts = serviceConfig.Hosts;
            var eligibleHosts = hosts?.Where(host => host.Value.Enabled && (host.Value.Type switch
            {
                NtpRequestType => serviceConfig.Agreement != 1,
                HttpRequestType => serviceConfig.Agreement != 0,
                _ => false,
            })).OrderBy(host => host.Value.Priority).ToArray();
            if (eligibleHosts == null || eligibleHosts.Length == 0)
            {
                LogPrintln("INFO: TimeSync skipped; no enabled servers match the selected protocol.", 0);
                return true;
            }

            using var requests = CancellationTokenSource.CreateLinkedTokenSource(token);
            int timeout = serviceConfig.Timeout < 1 ? 30000 : (int)Math.Min(int.MaxValue, serviceConfig.Timeout);
            var clock = Stopwatch.StartNew();
            requests.CancelAfter(timeout);
            var requestToken = requests.Token;
            var deadline = Task.Delay(System.Threading.Timeout.Infinite, requestToken);
            var tasks = eligibleHosts.Select(host => this.ReadServerTimeAsync(host.Key, host.Value.Type == NtpRequestType, clock, timeout, requestToken)).ToArray();
            var pending = tasks.Cast<Task>().ToList();
            pending.Add(deadline);
            try
            {
                while (pending.Count > 1 && !requestToken.IsCancellationRequested)
                {
                    var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                    if (finished is not Task<DateTime?> result)
                    {
                        break;
                    }

                    pending.Remove(finished);
                    if (await result.ConfigureAwait(false) is DateTime time && !requestToken.IsCancellationRequested && clock.ElapsedMilliseconds < timeout)
                    {
                        requests.Cancel();
                        return this.ApplyNetworkTime(time, token);
                    }
                }

                token.ThrowIfCancellationRequested();
                LogPrintln("Timeout occurred while fetching network time. Please check the logs for details.", WINtpError.Timeout);
                return false;
            }
            finally
            {
                requests.Cancel();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            LogPrintln($"Time synchronization failed: {e.Message}", WINtpError.TimeUpdate);
            return false;
        }
    }

    private void ApplyTimeServiceConfig()
    {
        var hosts = serviceConfig.Hosts;
        if (serviceConfig.Verbose)
        {
            StringBuilder info = new();
            info.AppendLine($"Verbose: {serviceConfig.Verbose}");
            info.AppendLine($"SyncMode: {serviceConfig.SyncMode}");
            info.AppendLine($"HighPrecisionSupported: {serviceConfig.HighPrecisionSupported}");
            info.AppendLine($"UseSsl: {serviceConfig.UseSsl}");
            info.AppendLine($"Timeout: {serviceConfig.Timeout}");
            info.AppendLine($"NetworkTimeout: {serviceConfig.NetworkTimeout}");
            info.AppendLine($"Delay: {serviceConfig.Delay}");
            info.AppendLine($"Agreement: {serviceConfig.Agreement}");
            info.AppendLine($"DisableWin32Time: {serviceConfig.DisableWin32Time}");
            info.AppendLine($"UserAgent: {serviceConfig.UserAgent}");
            if (hosts != null)
            {
                foreach (var item in hosts)
                {
                    info.AppendLine($"Server: {item.Key}, Type: {item.Value.Type} Priority: {item.Value.Priority}");
                }
            }

            Console.WriteLine(info.ToString());
            LogPrintln(info.ToString(), 0);
        }

        var keyName = "SYSTEM\\CurrentControlSet\\Services\\W32Time\\Parameters";
        var type = serviceConfig.DisableWin32Time ? "NoSync" : "NTP";
        try
        {
            using var subKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyName, true);
            var oldType = $"{subKey.GetValue("Type", string.Empty)}";
            Verbose($"I: Windows Time Service OldType: {oldType}, NewType: {type}");
            if (!type.Equals(oldType, StringComparison.OrdinalIgnoreCase))
            {
                subKey.SetValue("Type", type);
                Verbose($"I: Windows Time Service Set Type: {type}");
            }
            else
            {
                Verbose($"I: Windows Time Service Current Type: {type}");
            }
        }
        catch
        {
            Verbose($"E: Registry read/write failed!({keyName} - {type})");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
        public LUID_AND_ATTRIBUTES[] Privileges;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Millisecond;
    }

    [DataContract]
    public class WINtpServiceConfig
    {
        [DataMember(Name = "syncMode")]
        public int SyncMode { get; set; }

        [DataMember(Name = "highPrecision")]
        public bool HighPrecisionSupported { get; set; }

        [DataMember(Name = "offset")]
        public double Offset { get; set; }

        [DataMember(Name = "deviationOffset")]
        public double DeviationOffset { get; set; }

        [DataMember(Name = "verbose")]
        public bool Verbose { get; set; }

        [DataMember(Name = "useSsl")]
        public bool UseSsl { get; set; }

        [DataMember(Name = "disableWin32Time")]
        public bool DisableWin32Time { get; set; }

        [DataMember(Name = "delay")]
        public decimal Delay { get; set; }

        [DataMember(Name = "timeout")]
        public decimal Timeout { get; set; }

        [DataMember(Name = "networkTimeout")]
        public decimal NetworkTimeout { get; set; }

        [DataMember(Name = "agreement")]
        public int Agreement { get; set; }

        [DataMember(Name = "userAgent")]
        public string? UserAgent { get; set; }

        [DataMember(Name = "hosts")]
        public Dictionary<string, HostValue>? Hosts { get; set; }

        [DataContract]
        public class HostValue(int type, int priority, bool enabled)
        {
            [DataMember(Name = "type")]
            public int Type { get; set; } = type;

            [DataMember(Name = "priority")]
            public int Priority { get; set; } = priority;

            [DataMember(Name = "enabled")]
            public bool Enabled { get; set; } = enabled;
        }
    }
}