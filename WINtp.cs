using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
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
    private const double PreciseRateChange = 0.001;
    private const double LegacyProbeRateChange = 0.01;
    private const int RateProbeDuration = 2000;
    public const int NtpRequestType = 0;
    public const int HttpRequestType = 1;
    private const string EventLogName = "Application";
    private const string EventSourceName = "WINtp";
    private const string ClockRecoveryKey = @"SYSTEM\CurrentControlSet\Control\WINtpClockRecovery";
    private const string ClockRecoveryValue = "PendingAdjustment";
    private const string ClockAdjustmentMutex = @"Global\WINtp.ClockAdjustment";
    private const string ConfigWriteMutex = @"Global\WINtp.ConfigWrite";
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
    private static readonly string ConfigPath = Path.Combine(Path.GetDirectoryName(Wintp.Location)!, "config.json");
    private static bool permissionIsGranted = false;
    private static readonly HashSet<string> RegisteredEventSources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object EventLogSync = new();
    private readonly object serviceLock = new();
    private readonly object timeUpdateLock = new();
    private readonly HashSet<(string Host, bool IsNtp)> activeRequests = [];
    private CancellationTokenSource? serviceCancellation;

    private enum LogEvent
    {
        ServiceStarted = 100,
        ServiceStopped = 101,
        ServiceFailed = 102,
        StartupCompleted = 200,
        PeriodicCompleted = 201,
        NotConverged = 202,
        Skipped = 210,
        ScheduleSkipped = 211,
        FetchFailed = 220,
        SyncFailed = 221,
        ClockRestored = 230,
    }

    private enum ProgressiveResult
    {
        Completed,
        Unavailable,
        TimedOut,
        Diverged,
        Overshot,
        RestoreFailed,
    }

    private enum TOKEN_INFORMATION_CLASS
    {
        TokenUser = 1,
        TokenGroups,
        TokenPrivileges,
    }

    private sealed class SyncRound(bool startup)
    {
        public bool Startup { get; } = startup;

        public (string Host, bool IsNtp, double Rtt)? Source { get; set; }

        public (double Before, double? After, double Tolerance)? Offset { get; set; }

        public string? ModeNote { get; set; }

        public string? SourceNote { get; set; }

        public string? ConfigurationNote { get; set; }

        public ConcurrentDictionary<(string Host, bool IsNtp), string> FetchFailures { get; } = new();
    }

    public static void Main(string[]? args)
    {
        var pConfig = WithNamedLock(ConfigWriteMutex, 3000, LoadConfig);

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
        WithNamedLock(ConfigWriteMutex, 3000, () =>
        {
            serviceConfig.ConfigRevision = Guid.NewGuid().ToString("N");
            serviceConfig.HighPrecisionDirection = null;
            serviceConfig.LegacyDirection = null;
            serviceConfig.HighPrecisionSupported = false;
            WriteConfig(serviceConfig);
            return true;
        });
    }

    internal static WINtpServiceConfig? ReadSavedConfig()
    {
        using var json = new FileStream(ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return CreateConfigSerializer().ReadObject(json) as WINtpServiceConfig;
    }

    private static WINtpServiceConfig LoadConfig()
    {
        if (File.Exists(ConfigPath))
        {
            try
            {
                if (ReadSavedConfig() is { } saved)
                {
                    return saved;
                }
            }
            catch (SerializationException e)
            {
                Console.WriteLine($"无法解析配置文件 {ConfigPath}：{e.Message}");
            }
        }

        WINtpServiceConfig defaults = new()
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
        WriteConfig(defaults);
        return defaults;
    }

    private static DataContractJsonSerializer CreateConfigSerializer() =>
        new(typeof(WINtpServiceConfig), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });

    private static void WriteConfig(WINtpServiceConfig config)
    {
        var temporary = ConfigPath + ".tmp";
        using (var json = File.Create(temporary))
        using (var writer = JsonReaderWriterFactory.CreateJsonWriter(json, new UTF8Encoding(false), false, true, "  "))
        {
            CreateConfigSerializer().WriteObject(writer, config);
        }

        if (File.Exists(ConfigPath))
        {
            File.Replace(temporary, ConfigPath, ConfigPath + ".bak");
        }
        else
        {
            File.Move(temporary, ConfigPath);
        }
    }

    private void SaveClockDirections(int? precise, int? legacy)
    {
        serviceConfig.HighPrecisionDirection = precise;
        serviceConfig.LegacyDirection = legacy;
        serviceConfig.HighPrecisionSupported = precise is 1 or -1;
        WithNamedLock(ConfigWriteMutex, 3000, () =>
        {
            var saved = ReadSavedConfig();
            if (saved != null && saved.ConfigRevision == serviceConfig.ConfigRevision)
            {
                saved.HighPrecisionDirection = precise;
                saved.LegacyDirection = legacy;
                saved.HighPrecisionSupported = serviceConfig.HighPrecisionSupported;
                WriteConfig(saved);
            }

            return true;
        });
    }

    protected override void OnStart(string[]? args)
    {
        base.OnStart(args);
        lock (this.serviceLock)
        {
            CancellationTokenSource cancellation = new();
            this.serviceCancellation = cancellation;
            this.WriteEvent(LogEvent.ServiceStarted, "服务已启动");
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
            this.WriteEvent(LogEvent.ServiceStopped, "服务已停止");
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
                await this.SynchronizeAsync(token, startup: true).ConfigureAwait(false);
                await Task.Delay(3000, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                this.Stop();
                return;
            }

            var interval = (long)decimal.Ceiling(Math.Min(int.MaxValue, serviceConfig.Delay) * 1000);
            var clock = Stopwatch.StartNew();
            var nextTick = interval;
            round = Task.Run(() => this.SynchronizeAsync(token, startup: true));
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
                    this.WriteEvent(LogEvent.ScheduleSkipped, "上一轮仍在运行，本次未启动校时");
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
            this.WriteEvent(LogEvent.ServiceFailed, $"同步循环异常退出：{e.Message}");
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

        return permissionIsGranted;
    }

    private ProgressiveResult SetProgressiveTime(DateTime target, Stopwatch clock, CancellationToken token, double tolerance, bool precise)
    {
        int direction = precise ? serviceConfig.HighPrecisionDirection ?? 0 : serviceConfig.LegacyDirection ?? 1;
        if (direction is not (1 or -1) || !RequestPermission())
        {
            return ProgressiveResult.Unavailable;
        }

        return WithClockAdjustmentLock(() =>
        {
            RecoverClockAdjustment();
            if (!TryReadClockAdjustment(precise, out var original, out var increment, out var disabled))
            {
                return ProgressiveResult.Unavailable;
            }

            // 高精度接口按性能计数器频率换算 PPM；兼容接口按系统增量调速。
            var delta = precise ? (ulong)(Stopwatch.Frequency * PreciseRateChange) : increment / 2;
            if (delta == 0 || (precise && (original <= delta || original > ulong.MaxValue - delta)))
            {
                return ProgressiveResult.Unavailable;
            }

            var baseline = precise ? original : increment;
            var upper = precise ? baseline + delta : Math.Min(uint.MaxValue, baseline + delta);
            bool reverseDirection = direction < 0;
            return AdjustClock(
                target,
                clock,
                token,
                precise ? PreciseRateChange : 0.5,
                tolerance,
                speedUp => ApplyRecordedClockAdjustment(precise, original, disabled, (speedUp != reverseDirection) ? upper : baseline - delta),
                () => RestoreRecordedClockAdjustment(precise, original, disabled));
        });
    }

    private static T WithClockAdjustmentLock<T>(Func<T> action) => WithNamedLock(ClockAdjustmentMutex, 0, action);

    private static T WithNamedLock<T>(string name, int timeout, Func<T> action)
    {
        using Mutex mutex = new(false, name);
        try
        {
            if (!mutex.WaitOne(timeout))
            {
                throw new InvalidOperationException("另一个 WINtp 实例正在调整时钟速率或写入配置。");
            }
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例异常退出；当前线程已取得互斥锁。
        }

        try
        {
            return action();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static bool TryReadClockAdjustment(bool precise, out ulong adjustment, out ulong increment, out bool disabled)
    {
        if (precise)
        {
            return GetSystemTimeAdjustmentPrecise(out adjustment, out increment, out disabled);
        }

        bool read = GetSystemTimeAdjustment(out var legacyAdjustment, out var legacyIncrement, out disabled);
        adjustment = legacyAdjustment;
        increment = legacyIncrement;
        return read;
    }

    private static bool WriteClockAdjustment(bool precise, ulong adjustment, bool disabled) => precise
        ? SetSystemTimeAdjustmentPrecise(adjustment, disabled)
        : SetSystemTimeAdjustment((uint)adjustment, disabled);

    private static bool ApplyRecordedClockAdjustment(bool precise, ulong original, bool disabled, ulong applied)
    {
        // 易失注册表项随系统加载的注册表配置单元存在，不随 WINtp 进程退出而删除。
        using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(ClockRecoveryKey, Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree, Microsoft.Win32.RegistryOptions.Volatile)
            ?? throw new IOException("无法保存时钟速率恢复记录。");
        byte[] record = new byte[18];
        record[0] = precise ? (byte)1 : (byte)0;
        record[1] = disabled ? (byte)1 : (byte)0;
        BitConverter.GetBytes(original).CopyTo(record, 2);
        BitConverter.GetBytes(applied).CopyTo(record, 10);
        key.SetValue(ClockRecoveryValue, record, Microsoft.Win32.RegistryValueKind.Binary);
        return WriteClockAdjustment(precise, applied, false);
    }

    private static bool RestoreRecordedClockAdjustment(bool precise, ulong original, bool disabled)
    {
        if (!WriteClockAdjustment(precise, original, disabled))
        {
            return false;
        }

        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ClockRecoveryKey, true);
        key?.DeleteValue(ClockRecoveryValue, false);
        return true;
    }

    private static int ProbeClockDirection(bool precise, CancellationToken token)
    {
        return WithClockAdjustmentLock(() =>
        {
            RecoverClockAdjustment();
            if (!RequestPermission() || !TryReadClockAdjustment(precise, out var original, out var increment, out var disabled) || !disabled)
            {
                return 0;
            }

            double expected = precise ? PreciseRateChange : LegacyProbeRateChange;
            ulong baseline = precise ? original : increment;
            ulong delta = (ulong)((precise ? (double)Stopwatch.Frequency : increment) * expected);
            ulong maximum = precise ? ulong.MaxValue : uint.MaxValue;
            if (delta == 0 || baseline <= delta || baseline > maximum - delta)
            {
                return 0;
            }

            var positive = MeasureClockRate(precise, original, disabled, baseline + delta, token);
            if (!positive.HasValue)
            {
                return 0;
            }

            var negative = MeasureClockRate(precise, original, disabled, baseline - delta, token);
            return ClassifyClockDirection(positive.Value, negative ?? 0, expected);
        });
    }

    private static double? MeasureClockRate(bool precise, ulong original, bool disabled, ulong applied, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ApplyRecordedClockAdjustment(precise, original, disabled, applied))
        {
            RecoverClockAdjustment();
            return null;
        }

        try
        {
            if (!TryReadClockAdjustment(precise, out var current, out _, out var currentDisabled) || currentDisabled || current != applied)
            {
                return null;
            }

            long start = ReadPreciseClockSample(out long startTime);
            while (true)
            {
                token.WaitHandle.WaitOne(50);
                token.ThrowIfCancellationRequested();
                long end = ReadPreciseClockSample(out long endTime);
                double elapsed = (end - start) * 1000.0 / Stopwatch.Frequency;
                double difference = ((endTime - startTime) / 10000.0) - elapsed;
                if (Math.Abs(difference) > 35)
                {
                    return null;
                }

                if (elapsed >= RateProbeDuration)
                {
                    return TryReadClockAdjustment(precise, out current, out _, out currentDisabled) && !currentDisabled && current == applied
                        ? difference / elapsed
                        : null;
                }
            }
        }
        finally
        {
            if (!RestoreRecordedClockAdjustment(precise, original, disabled))
            {
                throw new InvalidOperationException("方向自检后未能恢复原时钟速率，已保留恢复记录。");
            }
        }
    }

    private static long ReadPreciseClockSample(out long systemTime)
    {
        long before = Stopwatch.GetTimestamp();
        GetSystemTimePreciseAsFileTime(out systemTime);
        return before + ((Stopwatch.GetTimestamp() - before) / 2);
    }

    private static int ClassifyClockDirection(double positive, double negative, double expected)
    {
        // 两次调速须方向相反，且幅度与本接口的测试量级相符。
        double minimum = expected * 0.3;
        double maximum = expected * 2;
        if (!(Math.Abs(positive) >= minimum && Math.Abs(positive) <= maximum) || !(Math.Abs(negative) >= minimum && Math.Abs(negative) <= maximum))
        {
            return 0;
        }

        return positive > 0 && negative < 0 ? 1 : positive < 0 && negative > 0 ? -1 : 0;
    }

    private static bool RecoverClockAdjustment()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ClockRecoveryKey, true);
        if (key?.GetValue(ClockRecoveryValue) is not { } value)
        {
            return false;
        }

        if (value is not byte[] record || record.Length != 18 || record[0] > 1 || record[1] > 1)
        {
            throw new InvalidDataException("时钟速率恢复记录无效，未覆盖当前设置。");
        }

        bool precise = record[0] != 0;
        bool disabled = record[1] != 0;
        ulong original = BitConverter.ToUInt64(record, 2);
        ulong applied = BitConverter.ToUInt64(record, 10);
        if ((!precise && (original > uint.MaxValue || applied > uint.MaxValue)) ||
            !TryReadClockAdjustment(precise, out var current, out _, out var currentDisabled))
        {
            throw new InvalidOperationException("无法核对遗留的时钟速率设置，未覆盖当前设置。");
        }

        bool alreadyRestored = currentDisabled == disabled && (disabled || current == original);
        if (alreadyRestored || currentDisabled || current != applied)
        {
            key.DeleteValue(ClockRecoveryValue, false);
            return false;
        }

        if (!RequestPermission() || !WriteClockAdjustment(precise, original, disabled))
        {
            throw new InvalidOperationException("恢复 WINtp 遗留的时钟速率失败，已保留恢复记录。");
        }

        key.DeleteValue(ClockRecoveryValue, false);
        return true;
    }

    private static ProgressiveResult AdjustClock(DateTime target, Stopwatch clock, CancellationToken token, double rateChange, double tolerance, Func<bool, bool> setRate, Func<bool> restore)
    {
        bool restored;
        ProgressiveResult result;
        token.ThrowIfCancellationRequested();

        var offset = (target - DateTime.UtcNow + clock.Elapsed).TotalMilliseconds;
        double initialDistance = Math.Abs(offset);
        if (initialDistance <= tolerance)
        {
            return ProgressiveResult.Completed;
        }

        if (clock.ElapsedMilliseconds >= ProgressiveTimeout)
        {
            return ProgressiveResult.TimedOut;
        }

        bool speedUp = offset > 0;
        token.ThrowIfCancellationRequested();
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
                if (token.IsCancellationRequested)
                {
                    // 先检查恢复结果；调用方随后再处理取消。
                    result = ProgressiveResult.Completed;
                    break;
                }

                if (distance <= tolerance)
                {
                    result = Math.Abs(remaining) <= tolerance ? ProgressiveResult.Completed : ProgressiveResult.Overshot;
                    break;
                }

                // 用单调时间推进目标；偏差明显扩大时提前恢复速率。
                if (distance > initialDistance + 20)
                {
                    result = ProgressiveResult.Diverged;
                    break;
                }

                int budget = ProgressiveTimeout - (int)elapsed.TotalMilliseconds;
                if (budget <= 0)
                {
                    result = ProgressiveResult.TimedOut;
                    break;
                }

                token.WaitHandle.WaitOne(GetProgressiveWait(distance - tolerance, rateChange, budget));
            }
        }
        finally
        {
            restored = restore();
        }

        return restored ? result : ProgressiveResult.RestoreFailed;
    }

    private static int GetProgressiveWait(double distanceToTolerance, double rateChange, int budget)
    {
        double estimatedMilliseconds = distanceToTolerance / rateChange;
        // 接近容差时提前复查，为线程唤醒和恢复速率留出余量。
        double delay = estimatedMilliseconds <= 500 ? Math.Min(50, estimatedMilliseconds / 2) : Math.Min(ProgressiveDelay, estimatedMilliseconds - 250);
        return (int)Math.Min(budget, Math.Max(1, Math.Floor(delay)));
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

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void GetSystemTimePreciseAsFileTime(out long value);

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

    private (DateTime Time, double RoundTripMilliseconds) GetNtpTime(string ntpServerUrl, int timeout, CancellationToken token)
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
        long started = Stopwatch.GetTimestamp();
        udp.Send(data);
        int received = udp.Receive(data);
        double roundTrip = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        return (ParseNtpResponse(data, received, requestTimestamp, now), roundTrip);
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

    private (DateTime Time, double RoundTripMilliseconds) GetHttpTime(string url, int timeout, CancellationToken token)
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
        long started = Stopwatch.GetTimestamp();
        using var response = (HttpWebResponse)req.GetResponse();
        double roundTrip = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        return (ParseHttpDate(response.Headers["Date"]), roundTrip);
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

    private static (string Source, string Title, EventLogEntryType Level) DescribeEvent(LogEvent kind) => kind switch
    {
        LogEvent.ServiceStarted or LogEvent.ServiceStopped => ("service", "服务状态", EventLogEntryType.Information),
        LogEvent.ServiceFailed => ("error", "服务异常", EventLogEntryType.Error),
        LogEvent.StartupCompleted => ("init", "启动校时", EventLogEntryType.Information),
        LogEvent.PeriodicCompleted or LogEvent.NotConverged => ("sync", "周期校时", EventLogEntryType.Information),
        LogEvent.Skipped or LogEvent.ScheduleSkipped => ("skip", "跳过校时", EventLogEntryType.Information),
        LogEvent.FetchFailed or LogEvent.SyncFailed => ("error", "校时失败", EventLogEntryType.Error),
        LogEvent.ClockRestored => ("restore", "时钟恢复", EventLogEntryType.Information),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string EnsureEventSourceRegistered(string source)
    {
        lock (EventLogSync)
        {
            if (RegisteredEventSources.Contains(source))
            {
                return source;
            }

            try
            {
                using var appLogKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\EventLog\{EventLogName}\{source}", false);
                if (appLogKey == null)
                {
                    EventLog.CreateEventSource(source, EventLogName);
                }

                RegisteredEventSources.Add(source);
                return source;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // 普通用户无法注册新来源时，沿用原有 WINtp 来源。
                return EventSourceName;
            }
        }
    }

    private void WriteEvent(LogEvent kind, string summary, SyncRound? round = null)
    {
        try
        {
            var (suffix, title, level) = DescribeEvent(kind);
            if (!serviceConfig.Verbose && level == EventLogEntryType.Information)
            {
                return;
            }

            string text = FormatEvent(kind, title, summary, round);
            var source = EnsureEventSourceRegistered($"{EventSourceName}:{suffix}");
            using EventLog log = new(EventLogName, ".", source);
            log.WriteEntry(text, level, (int)kind);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"无法写入 WINtp 事件 {(int)kind}：{e.Message}");
        }
    }

    private static string FormatEvent(LogEvent kind, string title, string summary, SyncRound? round)
    {
        var text = new StringBuilder($"[{title}] {summary}");
        if (round == null)
        {
            return text.ToString();
        }

        if (round.Source is { } source)
        {
            text.Append($"\r\n来源：{source.Host} · {ProtocolName(source.IsNtp)} · RTT {FormatNumber(source.Rtt)} ms");
        }

        if (round.Offset is { } offset)
        {
            string limit = $"容差 ±{FormatNumber(offset.Tolerance)} ms";
            string before = FormatSignedMilliseconds(offset.Before);
            if (offset.After is double after)
            {
                double change = Math.Round(Math.Abs(offset.Before) - Math.Abs(after), 1, MidpointRounding.AwayFromZero);
                string delta = change == 0 ? "基本不变" : $"{(change > 0 ? "缩小" : "扩大")} {FormatNumber(Math.Abs(change))} ms";
                text.Append($"\r\n偏差：{before} → {FormatSignedMilliseconds(after)} ms，{delta}（{limit}）");
            }
            else
            {
                text.Append($"\r\n偏差：{before} ms（{limit}）");
            }
        }

        if (round.ModeNote is { } mode)
        {
            text.Append($"\r\n模式：{mode}");
        }

        if (round.SourceNote is { } note)
        {
            text.Append($"\r\n取时：{note}");
        }

        if (kind == LogEvent.FetchFailed && !round.FetchFailures.IsEmpty)
        {
            var failures = round.FetchFailures.ToArray();
            foreach (var failure in failures.OrderBy(item => item.Key.Host, StringComparer.Ordinal).ThenBy(item => item.Key.IsNtp).Take(8))
            {
                text.Append($"\r\n- {failure.Key.Host} · {ProtocolName(failure.Key.IsNtp)}：{failure.Value}");
            }

            if (failures.Length > 8)
            {
                text.Append($"\r\n- 另有 {failures.Length - 8} 个来源未取得有效时间");
            }
        }

        if (round.ConfigurationNote is { } config)
        {
            text.Append($"\r\n系统设置：{config}");
        }

        return text.ToString();
    }

    private static string ProtocolName(bool isNtp) => isNtp ? "NTP" : "HTTP";

    private static string FormatNumber(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    private static string FormatSignedMilliseconds(double value) => value.ToString("+0.0;-0.0;+0.0", CultureInfo.InvariantCulture);

    private Task<(DateTime Time, double RoundTripMilliseconds)?>? StartNetworkAttempt(string host, bool isNtp, int timeout, CancellationToken roundToken, SyncRound round)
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
        return Task.Run<(DateTime Time, double RoundTripMilliseconds)?>(() =>
        {
            using (attempt)
            {
                var token = attempt.Token;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var sample = isNtp ? this.GetNtpTime(host, timeout, token) : this.GetHttpTime(host, timeout, token);
                    ValidateTimeDeviation(sample.Time.AddMilliseconds(serviceConfig.Offset * 1000), DateTime.UtcNow);
                    return token.IsCancellationRequested ? null : sample;
                }
                catch (Exception e)
                {
                    if (!token.IsCancellationRequested)
                    {
                        round.FetchFailures[(host, isNtp)] = e.Message;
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

    private async Task<(DateTime Time, double RoundTripMilliseconds)?> ReadServerTimeAsync(string host, bool isNtp, Stopwatch clock, int roundTimeout, CancellationToken token, SyncRound round)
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
                var attempt = this.StartNetworkAttempt(host, isNtp, timeout, token, round);
                if (attempt != null && await Task.WhenAny(attempt, Task.Delay(timeout, token)).ConfigureAwait(false) == attempt &&
                    await attempt.ConfigureAwait(false) is { } time && !token.IsCancellationRequested && clock.ElapsedMilliseconds < deadline)
                {
                    return time;
                }

                if (!token.IsCancellationRequested)
                {
                    round.FetchFailures.TryAdd((host, isNtp), attempt == null ? "上一次请求尚未退出" : "未在请求时限内取得有效响应");
                }

                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return null;
    }

    private (LogEvent Kind, string Summary) ApplyNetworkTime(DateTime time, CancellationToken token, SyncRound round)
    {
        lock (this.timeUpdateLock)
        {
            token.ThrowIfCancellationRequested();
            var t = time.AddMilliseconds(serviceConfig.Offset * 1000);
            var localPCTime = DateTime.UtcNow;
            var clock = Stopwatch.StartNew();
            var initialOffset = (localPCTime - t).TotalMilliseconds;
            var deviation = Math.Abs(initialOffset);
            var tolerance = serviceConfig.DeviationOffset * 1000;
            round.Offset = (initialOffset, null, tolerance);
            if (!round.Startup && deviation <= tolerance)
            {
                return (LogEvent.Skipped, "偏差在容差内，未调整时钟");
            }

            var syncMode = round.Startup ? 1 : serviceConfig.SyncMode;
            if (syncMode == 2 && deviation > tolerance + (ProgressiveTimeout * PreciseRateChange))
            {
                round.ModeNote = "偏差超出高精度单轮预计修正范围，改用兼容模式";
                syncMode = 3;
            }

            var progressive = ProgressiveResult.Unavailable;
            if (syncMode == 2)
            {
                try
                {
                    progressive = this.SetProgressiveTime(t, clock, token, tolerance, precise: true);
                }
                catch (EntryPointNotFoundException)
                {
                    // 交给下面的兼容模式分支统一记录。
                }

                if (progressive == ProgressiveResult.Diverged)
                {
                    token.ThrowIfCancellationRequested();
                    this.SaveClockDirections(0, serviceConfig.LegacyDirection);
                }
            }

            if (syncMode == 3 || (syncMode == 2 && progressive is ProgressiveResult.Unavailable or ProgressiveResult.Diverged))
            {
                if (syncMode == 2)
                {
                    round.ModeNote = progressive == ProgressiveResult.Diverged
                        ? "高精度调速使偏差扩大，恢复原速率后改用兼容模式"
                        : "高精度接口不可用或方向未确认，改用兼容模式";
                }

                progressive = this.SetProgressiveTime(t, clock, token, tolerance, precise: false);
                syncMode = 3;
            }

            string? failure = progressive switch
            {
                ProgressiveResult.Diverged => "渐进调速使偏差扩大，已恢复原时钟速率",
                ProgressiveResult.Overshot => "渐进校时越过目标且超出容差，已恢复原时钟速率",
                ProgressiveResult.TimedOut => "渐进校时达到单轮 30 秒上限，已恢复原时钟速率",
                ProgressiveResult.RestoreFailed => "恢复原时钟速率失败",
                _ => null,
            };
            if (failure != null)
            {
                round.Offset = (initialOffset, (DateTime.UtcNow - t - clock.Elapsed).TotalMilliseconds, tolerance);
                string mode = syncMode == 2 ? "高精度模式" : "兼容模式";
                return (progressive is ProgressiveResult.RestoreFailed or ProgressiveResult.Diverged ? LogEvent.SyncFailed : LogEvent.NotConverged, $"{mode}：{failure}");
            }

            token.ThrowIfCancellationRequested();
            var adjusted = progressive == ProgressiveResult.Completed;
            var stepTarget = t + clock.Elapsed;
            if (!adjusted && syncMode == 1 && RequestPermission())
            {
                SystemTime st = new()
                {
                    Year = (ushort)stepTarget.Year,
                    Month = (ushort)stepTarget.Month,
                    Day = (ushort)stepTarget.Day,
                    Hour = (ushort)stepTarget.Hour,
                    Minute = (ushort)stepTarget.Minute,
                    Second = (ushort)stepTarget.Second,
                    Millisecond = (ushort)stepTarget.Millisecond,
                };
                adjusted = SetSystemTime(ref st);
            }

            double remaining = (DateTime.UtcNow - t - clock.Elapsed).TotalMilliseconds;
            round.Offset = (initialOffset, remaining, tolerance);
            if (!adjusted)
            {
                return (LogEvent.SyncFailed, syncMode is 2 or 3
                    ? "渐进校时接口不可用，未直接写入系统时间"
                    : "写入系统时间失败");
            }

            string action = syncMode switch
            {
                2 => "高精度渐进校准完成",
                3 => "兼容模式渐进校准完成",
                _ => "已直接设置系统时间",
            };
            string status = Math.Abs(remaining) <= tolerance ? "偏差已达标" : "实测偏差仍超出容差";
            return (round.Startup ? LogEvent.StartupCompleted : LogEvent.PeriodicCompleted, $"{action}，{status}");
        }
    }

    private async Task WaitForNetworkReadyAsync(int maxWaitMilliseconds, CancellationToken token)
    {
        if (NetworkInterface.GetIsNetworkAvailable())
        {
            return;
        }

        var waitClock = Stopwatch.StartNew();
        while (!NetworkInterface.GetIsNetworkAvailable() && waitClock.ElapsedMilliseconds < maxWaitMilliseconds)
        {
            int slice = (int)Math.Min(1000, maxWaitMilliseconds - waitClock.ElapsedMilliseconds);
            if (slice <= 0)
            {
                break;
            }

            await Task.Delay(slice, token).ConfigureAwait(false);
        }
    }

    private async Task<bool> SynchronizeAsync(CancellationToken token, bool startup = false)
    {
        SyncRound round = new(startup);
        try
        {
            lock (this.timeUpdateLock)
            {
                token.ThrowIfCancellationRequested();
                using var recoveryKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ClockRecoveryKey);
                bool recovered = recoveryKey?.GetValue(ClockRecoveryValue) != null && WithClockAdjustmentLock(RecoverClockAdjustment);
                if (startup && serviceConfig.SyncMode is 2 or 3 &&
                    (serviceConfig.HighPrecisionDirection == null || serviceConfig.LegacyDirection == null))
                {
                    var precise = serviceConfig.HighPrecisionDirection;
                    if (precise == null)
                    {
                        try
                        {
                            precise = ProbeClockDirection(true, token);
                        }
                        catch (EntryPointNotFoundException)
                        {
                            precise = 0;
                        }
                    }

                    var legacy = serviceConfig.LegacyDirection ?? ProbeClockDirection(false, token);
                    token.ThrowIfCancellationRequested();
                    this.SaveClockDirections(precise, legacy);
                }

                round.ConfigurationNote = this.ApplyTimeServiceConfig();
                if (recovered)
                {
                    this.WriteEvent(LogEvent.ClockRestored, "已恢复上次遗留的时钟速率设置");
                }
            }

            if (serviceConfig.SyncMode is < 1 or > 3)
            {
                this.WriteEvent(LogEvent.Skipped, "当前配置已停用时间同步", round);
                return true;
            }

            var hosts = serviceConfig.Hosts;
            var eligibleHosts = hosts?.Where(host => host.Value.Enabled && (host.Value.Type switch
            {
                NtpRequestType => startup || serviceConfig.Agreement != 1,
                HttpRequestType => !startup && serviceConfig.Agreement != 0,
                _ => false,
            })).OrderBy(host => host.Value.Priority).ToArray();
            if (eligibleHosts == null || eligibleHosts.Length == 0)
            {
                this.WriteEvent(LogEvent.Skipped, startup ? "未启用 NTP 服务器，未执行启动校时" : "没有符合所选协议的已启用来源", round);
                return true;
            }

            int timeout = serviceConfig.Timeout < 1 ? 30000 : (int)Math.Min(int.MaxValue, serviceConfig.Timeout);
            if (startup)
            {
                await this.WaitForNetworkReadyAsync(Math.Max(timeout, 60000), token).ConfigureAwait(false);
            }

            var ntpHosts = eligibleHosts.Where(host => host.Value.Type == NtpRequestType).ToArray();
            var httpHosts = eligibleHosts.Where(host => host.Value.Type == HttpRequestType).ToArray();
            var clock = Stopwatch.StartNew();

            // 混合模式为 HTTP 后备预留一次请求的预算，且至少给 NTP 一半时间。
            int ntpDeadline = httpHosts.Length == 0 ? timeout : timeout - Math.Min(netTimeout, timeout / 2);
            var sample = await this.FetchTimeAsync(ntpHosts, true, clock, ntpDeadline, token, round).ConfigureAwait(false);
            if (sample == null && httpHosts.Length > 0)
            {
                sample = await this.FetchTimeAsync(httpHosts, false, clock, timeout, token, round).ConfigureAwait(false);
                if (sample != null && ntpHosts.Length > 0)
                {
                    round.SourceNote = "NTP 未取得有效时间，已改用 HTTP";
                }
            }

            token.ThrowIfCancellationRequested();
            if (sample is { } selected)
            {
                round.Source = (selected.Host, selected.IsNtp, selected.RoundTripMilliseconds);
                var hostsForProtocol = selected.IsNtp ? ntpHosts : httpHosts;
                if (round.SourceNote == null && hostsForProtocol.Length > 0 && selected.Host != hostsForProtocol[0].Key &&
                    round.FetchFailures.ContainsKey((hostsForProtocol[0].Key, selected.IsNtp)))
                {
                    round.SourceNote = $"首选来源 {hostsForProtocol[0].Key} 的请求未成功，已使用备用来源";
                }

                var result = this.ApplyNetworkTime(selected.Time, token, round);
                this.WriteEvent(result.Kind, result.Summary, round);
                return result.Kind is LogEvent.StartupCompleted or LogEvent.PeriodicCompleted or LogEvent.Skipped;
            }

            this.WriteEvent(LogEvent.FetchFailed, startup ? "启动时未取得有效 NTP 时间，未写入系统时钟" : "取时预算内未取得有效时间，未校时", round);
            return false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            this.WriteEvent(LogEvent.SyncFailed, $"{(startup ? "启动校时" : "周期校时")}遇到异常：{e.Message}", round);
            return false;
        }
    }

    private async Task<(DateTime Time, double RoundTripMilliseconds, string Host, bool IsNtp)?> FetchTimeAsync(KeyValuePair<string, WINtpServiceConfig.HostValue>[] hosts, bool isNtp, Stopwatch clock, int deadlineMilliseconds, CancellationToken token, SyncRound round)
    {
        token.ThrowIfCancellationRequested();
        long remaining = deadlineMilliseconds - clock.ElapsedMilliseconds;
        if (hosts.Length == 0 || remaining <= 0)
        {
            foreach (var host in hosts)
            {
                round.FetchFailures.TryAdd((host.Key, isNtp), "取时预算已耗尽，未发出请求");
            }

            return null;
        }

        using var requests = CancellationTokenSource.CreateLinkedTokenSource(token);
        requests.CancelAfter((int)remaining);
        var requestToken = requests.Token;
        var deadline = Task.Delay(System.Threading.Timeout.Infinite, requestToken);
        var tasks = hosts.Select(async host => (Sample: await this.ReadServerTimeAsync(host.Key, isNtp, clock, deadlineMilliseconds, requestToken, round).ConfigureAwait(false), Host: host.Key)).ToArray();
        var pending = tasks.Cast<Task>().ToList();
        pending.Add(deadline);
        try
        {
            while (pending.Count > 1 && !requestToken.IsCancellationRequested)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                if (finished is not Task<((DateTime Time, double RoundTripMilliseconds)? Sample, string Host)> result)
                {
                    break;
                }

                pending.Remove(finished);
                var sample = await result.ConfigureAwait(false);
                if (sample.Sample is { } time && !requestToken.IsCancellationRequested && clock.ElapsedMilliseconds < deadlineMilliseconds)
                {
                    return (time.Time, time.RoundTripMilliseconds, sample.Host, isNtp);
                }
            }

            foreach (var host in hosts)
            {
                round.FetchFailures.TryAdd((host.Key, isNtp), "未在取时预算内取得有效响应");
            }

            return null;
        }
        finally
        {
            requests.Cancel();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    internal static string DescribePreciseDirection(int? direction) => direction switch
    {
        1 => "增值加速、减值减速",
        -1 => "增值减速、减值加速",
        0 => "方向未确认",
        _ => "待检测",
    };

    private string? ApplyTimeServiceConfig()
    {
        const string keyName = "SYSTEM\\CurrentControlSet\\Services\\W32Time\\Parameters";
        var type = serviceConfig.DisableWin32Time ? "NoSync" : "NTP";
        try
        {
            using var subKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyName, true);
            if (subKey == null)
            {
                return "未找到 Windows Time 配置，未修改";
            }

            var oldType = $"{subKey.GetValue("Type", string.Empty)}";
            if (!type.Equals(oldType, StringComparison.OrdinalIgnoreCase))
            {
                subKey.SetValue("Type", type);
                return $"Windows Time 同步类型已设为 {type}";
            }

            return null;
        }
        catch (Exception e)
        {
            return $"无法更新 Windows Time 同步类型：{e.Message}";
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

        [DataMember(Name = "highPrecisionDirection", EmitDefaultValue = false)]
        public int? HighPrecisionDirection { get; set; }

        [DataMember(Name = "legacyDirection", EmitDefaultValue = false)]
        public int? LegacyDirection { get; set; }

        [DataMember(Name = "configRevision", EmitDefaultValue = false)]
        public string? ConfigRevision { get; set; }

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