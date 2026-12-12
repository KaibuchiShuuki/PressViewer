using System.IO;
using System.IO.Pipes;
using System.Text;

namespace PressViewer.Services;

/// <summary>
/// 与统计服务 XAssistant.UsageTracker 的命名管道通信。
/// 服务跑在 Session 0，读不到交互会话的最后输入时间，所以由界面进程把空闲秒数报给它；
/// 超过十分钟没输入，服务端就停表（睡眠、合盖由服务端的电源通知处理）。
/// </summary>
internal static class UsageTrackerClient
{
    private const string PipeName = "UsageTrackerPipe";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    /// <summary>界面进程常驻上报的间隔；要比服务端的空闲有效期（60 秒）短。</summary>
    private static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(25);

    /// <summary>上报空闲秒数并取回今日累计秒数；连不上或超时返回 -1。</summary>
    public static async Task<long> ReportAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous
            );
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(CallTimeout);
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);

            var payload = Encoding.UTF8.GetBytes($"idle={ProcessUsageTracker.UserIdleSeconds()}");
            await client.WriteAsync(payload, 0, payload.Length, cts.Token).ConfigureAwait(false);
            await client.FlushAsync(cts.Token).ConfigureAwait(false);

            var buffer = new byte[64];
            var read = await client.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false);
            if (read <= 0)
                return -1;
            var data = Encoding.UTF8.GetString(buffer, 0, read).Trim();
            return long.TryParse(data, out var seconds) ? seconds : -1;
        }
        catch
        {
            // 服务没跑、不是管理员、正在重启：都按「这次没问到」处理，下一次再试
            return -1;
        }
    }

    /// <summary>
    /// 启动常驻上报。托盘常驻期间一直有效，和用户打开哪个页面无关；
    /// 返回的句柄负责停止上报。
    /// </summary>
    public static IDisposable StartReporter()
    {
        return new System.Threading.Timer(
            _ =>
            {
                _ = ReportAsync();
            },
            null,
            TimeSpan.Zero,
            ReportInterval
        );
    }
}
