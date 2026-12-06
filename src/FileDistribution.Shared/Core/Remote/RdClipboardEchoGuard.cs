namespace FileDistribution.Core.Remote;

/// <summary>
/// 剪贴板回环守卫（进程级）。
///
/// 场景：同一台机器上可能同时存在多个剪贴板同步实例（例如本程序既作为主站又作为从站），
/// 多个实例监听的是同一份系统剪贴板。若某个实例把远端内容写进了本机剪贴板，
/// 其它实例会看到"剪贴板变了"并把它再发出去，形成乒乓循环。
///
/// 这里用一份进程级的"最近应用过的远端内容指纹"清单拦住这种情况：
/// 应用远端内容后登记指纹，任何实例轮询到相同指纹时都不再回传。
/// 指纹只在短时间内有效，避免用户随后复制同样的内容时误被拦下。
/// </summary>
public static class RdClipboardEchoGuard
{
    /// <summary>指纹的有效期：超过这个时间就认为用户可能又复制了同样的内容。</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);

    /// <summary>最多保留多少条指纹。</summary>
    private const int MaxEntries = 32;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, DateTime> Applied = new(StringComparer.Ordinal);

    /// <summary>登记一条"刚由远端写入本机剪贴板"的内容指纹。</summary>
    public static void MarkApplied(string hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return;
        }

        lock (Sync)
        {
            Prune();
            Applied[hash] = DateTime.UtcNow;
        }
    }

    /// <summary>判断某条指纹是否刚刚由远端写入（是则不应再回传）。</summary>
    public static bool IsSuppressed(string hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return false;
        }

        lock (Sync)
        {
            Prune();
            return Applied.ContainsKey(hash);
        }
    }

    private static void Prune()
    {
        if (Applied.Count == 0)
        {
            return;
        }

        var threshold = DateTime.UtcNow - Lifetime;
        var expired = Applied.Where(kv => kv.Value < threshold).Select(kv => kv.Key).ToList();
        foreach (var key in expired)
        {
            Applied.Remove(key);
        }

        if (Applied.Count <= MaxEntries)
        {
            return;
        }

        foreach (var key in Applied.OrderBy(kv => kv.Value).Take(Applied.Count - MaxEntries).Select(kv => kv.Key).ToList())
        {
            Applied.Remove(key);
        }
    }
}
