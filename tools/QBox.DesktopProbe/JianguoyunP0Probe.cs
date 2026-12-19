using System.IO;
using System.Text;
using System.Text.Json;
using QBox.Core.Notes.Sync;
using QBox.Windows.Notes;

namespace QBox.DesktopProbe;

/// <summary>
/// 独立隔离的 P0 坚果云真实 WebDAV 能力探针（仅读写随机 _probe_* 目录，严禁在报告/日志输出密码或账号全文）。
/// </summary>
internal static class JianguoyunP0Probe
{
    public static async Task<int> RunAsync(string[] args)
    {
        var account = Environment.GetEnvironmentVariable("QBOX_P0_ACCOUNT");
        var password = Environment.GetEnvironmentVariable("QBOX_P0_PASSWORD");
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(password))
        {
            Console.WriteLine("P0 真实坚果云探针需要本机环境变量 QBOX_P0_ACCOUNT 与 QBOX_P0_PASSWORD（应用密码）。");
            Console.WriteLine("为安全起见，请勿将密码写入命令行参数、工单或截图。");
            return 2;
        }

        var rounds = 30;
        var probePrefix = $"{SyncProtocolConstants.RemoteRootPrefix}_probe_{Guid.NewGuid().ToString("N")[..12]}/";
        var report = new List<object>();

        using var clientA = new JianguoyunClient(account, password, SyncCreateMode.IfNoneMatchStar);
        using var clientB = new JianguoyunClient(account, password, SyncCreateMode.IfNoneMatchStar);

        Console.WriteLine($"开始 P0 探针，账号={SyncCanonical.MaskAccount(account)}，隔离前缀={probePrefix}");

        // 0. 冷启动只读探测固定祖先集合（先不建任何目录，直接记录各层级真实返回码以排查 HTTP 409）。
        var ancestorChecks = new List<object>();
        foreach (var level in new[] { "", "QBox/", "QBox/NotesSync/", SyncProtocolConstants.RemoteRootPrefix })
        {
            var probeRes = await clientA.ProbeCollectionAsync(level, CancellationToken.None);
            ancestorChecks.Add(new
            {
                stage = "cold_start_ancestor_probe",
                method = "PROPFIND Depth 0",
                pathLevel = string.IsNullOrEmpty(level) ? "/dav/" : level,
                status = probeRes.Status.ToString(),
                code = probeRes.HttpStatusCode,
                davError = probeRes.DavError ?? ""
            });
        }
        report.Add(new { step = "cold_start_ancestors", checks = ancestorChecks });

        // 1. 探测根路径与创建测试集合。
        var ensure = await clientA.EnsureCollectionAsync(probePrefix, CancellationToken.None);
        report.Add(new { step = "ensure_collection", status = ensure.Status.ToString(), code = ensure.HttpStatusCode });

        // 2. If-None-Match: * 只创建语义验证：写入 A，再尝试写入 B。
        var target = probePrefix + "overwrite-check.json";
        var bytesA = Encoding.UTF8.GetBytes("{\"payload\":\"A\"}");
        var bytesB = Encoding.UTF8.GetBytes("{\"payload\":\"B\"}");
        var putA = await clientA.PutImmutableAsync(target, bytesA, "application/json", CancellationToken.None);
        var putB = await clientB.PutImmutableAsync(target, bytesB, "application/json", CancellationToken.None);
        var readBack = await clientA.GetAsync(target, CancellationToken.None);
        var keptA = readBack.Status == CloudGetStatus.Found && readBack.Content != null && readBack.Content.AsSpan().SequenceEqual(bytesA);
        report.Add(new { step = "if_none_match_star", putA = putA.Status.ToString(), putB = putB.Status.ToString(), keptA });

        // 3. 并发空槽位竞争验证（默认 30 轮）。
        int singleWinnerRounds = 0, overwriteCount = 0;
        for (var i = 1; i <= rounds; i++)
        {
            var slot = $"{probePrefix}race-{i:D3}.json";
            var payload1 = Encoding.UTF8.GetBytes($"{{\"round\":{i},\"writer\":\"A\"}}");
            var payload2 = Encoding.UTF8.GetBytes($"{{\"round\":{i},\"writer\":\"B\"}}");
            var tasks = new[]
            {
                clientA.PutImmutableAsync(slot, payload1, "application/json", CancellationToken.None),
                clientB.PutImmutableAsync(slot, payload2, "application/json", CancellationToken.None)
            };
            var results = await Task.WhenAll(tasks);
            var winners = results.Count(r => r.Status == CloudPutStatus.Created);
            var finalGet = await clientA.GetAsync(slot, CancellationToken.None);
            var matches1 = finalGet.Content?.AsSpan().SequenceEqual(payload1) == true;
            var matches2 = finalGet.Content?.AsSpan().SequenceEqual(payload2) == true;
            if (winners == 1 && (matches1 || matches2)) singleWinnerRounds++;
            if (winners > 1) overwriteCount++;
        }
        report.Add(new { step = "concurrent_slot_race", rounds, singleWinnerRounds, overwriteCount });

        var outPath = Path.Combine(AppContext.BaseDirectory, $"jianguoyun-p0-report-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json");
        await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(new
        {
            executedAt = DateTimeOffset.UtcNow,
            maskedAccount = SyncCanonical.MaskAccount(account),
            probePrefix,
            results = report
        }, SyncCanonical.PrettyJsonOptions), new UTF8Encoding(false));
        Console.WriteLine($"P0 脱敏报告已生成：{outPath}");
        return overwriteCount == 0 && keptA ? 0 : 1;
    }
}
