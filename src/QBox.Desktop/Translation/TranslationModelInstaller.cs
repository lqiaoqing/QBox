using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using QBox.Core.Translation;

namespace QBox.Desktop.Translation;

internal enum TranslationComponent { Runtime, Model, Dictionary }
internal sealed record TranslationInstallStatus(TranslationComponent Component, bool Installed, long Bytes);
internal sealed record TranslationInstallProgress(string Message, int? Percent = null);

internal sealed class TranslationModelInstaller(string directory)
{
    internal const string ModelLabel = "HY-MT1.5 1.8B · Q4_K_M";
    private const string RuntimeVersion = "b12855";
    private const string ModelAsset = "/tencent/HY-MT1.5-1.8B-GGUF/resolve/265b2e615a7dc9b06c435dc878829ad99a512ba2/HY-MT1.5-1.8B-Q4_K_M.gguf";
    private const string DictionarySource = "https://raw.githubusercontent.com/skywind3000/ECDICT/9c46923fb81a2eb6c264a3a1689562ea7bc56b6a/ecdict.csv";
    private const long MaxArchiveBytes = 8L * 1024 * 1024 * 1024;
    private static readonly HttpClient Downloads = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    private sealed record Asset(string Name, string Sha256, string Mirror, string Official);

    private string CacheDirectory => Path.Combine(directory, "cache");
    private string RuntimeRoot => Path.Combine(directory, "runtime", "llama-server");
    private string RuntimeFolder(string flavor) => Path.Combine(RuntimeRoot, flavor);
    internal string RuntimePath(string flavor) => Path.Combine(RuntimeFolder(flavor), "llama-server.exe");
    internal string ModelPath => Path.Combine(directory, "models", "hy-mt-1.8b-q4_k_m.gguf");
    internal string DictionaryPath => Path.Combine(directory, "dict", "ecdict.qdict");
    internal bool HasRuntime => File.Exists(RuntimePath("cpu")) || File.Exists(RuntimePath("vulkan"));
    internal bool HasModel => File.Exists(ModelPath);
    internal bool HasDictionary => File.Exists(DictionaryPath);

    private static Asset RuntimeAsset(string flavor, string sha)
    {
        var name = $"llama-{RuntimeVersion}-bin-win-{flavor}-x64.zip";
        var url = $"https://github.com/ggml-org/llama.cpp/releases/download/{RuntimeVersion}/{name}";
        return new(name, sha, "https://ghfast.top/" + url, url);
    }

    private static readonly Asset Cpu = RuntimeAsset("cpu", "1779f4a2536035a2e0e83d8c405705dc335e656962da28ad0e2696563c4d9959");
    private static readonly Asset Vulkan = RuntimeAsset("vulkan", "914ede435f4d4ef96879e72812df13cd2d92398a53643aea3489fde8d8d76efc");
    private static readonly Asset Model = new("HY-MT1.5-1.8B-Q4_K_M.gguf",
        "4383ac0c3c8e476de98ff979c2a3f069f8c4fb385e7860cf2d28da896cc477c7",
        "https://hf-mirror.com" + ModelAsset, "https://huggingface.co" + ModelAsset);
    private static readonly Asset Dictionary = new("ecdict-9c46923.csv",
        "D1ECBDF9EE2B920AFB6F430CA6B6BB9F559588CF0DFF86E04BD255F9390843CC",
        "https://ghfast.top/" + DictionarySource, DictionarySource);

    internal TranslationInstallStatus GetStatus(TranslationComponent component) => component switch
    {
        TranslationComponent.Runtime => new(component, HasRuntime, Directory.Exists(RuntimeRoot)
            ? Directory.EnumerateFiles(RuntimeRoot, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length) : 0),
        TranslationComponent.Model => new(component, HasModel, FileBytes(ModelPath)),
        _ => new(component, HasDictionary, FileBytes(DictionaryPath))
    };

    internal async Task InstallAsync(TranslationComponent component, string? localPath,
        IProgress<TranslationInstallProgress> progress, CancellationToken token)
    {
        using var installationLock = LockInstallation();
        var stage = Path.Combine(directory, "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            switch (component)
            {
                case TranslationComponent.Runtime:
                    if (localPath != null)
                    {
                        await InstallRuntimeZipAsync(localPath, stage, null, token).ConfigureAwait(false);
                    }
                    else
                    {
                        if (!File.Exists(RuntimePath("cpu")))
                        {
                            var package = await GetPackageAsync(Cpu, progress, token).ConfigureAwait(false);
                            await InstallRuntimeZipAsync(package, Path.Combine(stage, "cpu"), "cpu", token).ConfigureAwait(false);
                        }
                        if (!File.Exists(RuntimePath("vulkan")) && File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")))
                        {
                            try
                            {
                                var package = await GetPackageAsync(Vulkan, progress, token).ConfigureAwait(false);
                                await InstallRuntimeZipAsync(package, Path.Combine(stage, "vulkan"), "vulkan", token).ConfigureAwait(false);
                            }
                            catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException)
                            {
                                progress.Report(new("Vulkan 安装失败，已保留可用的 CPU 运行时。", 100));
                                return;
                            }
                        }
                    }
                    break;
                case TranslationComponent.Model:
                    await InstallModelAsync(localPath, stage, progress, token).ConfigureAwait(false);
                    break;
                case TranslationComponent.Dictionary:
                    var dictionaryPackage = localPath ?? await GetPackageAsync(Dictionary, progress, token).ConfigureAwait(false);
                    var csv = await ResolvePayloadAsync(dictionaryPackage, stage, ".csv", token).ConfigureAwait(false);
                    progress.Report(new("正在构建离线词典索引…"));
                    await Task.Run(() => EcdictIndex.BuildFromCsv(csv, DictionaryPath, token), token).ConfigureAwait(false);
                    break;
            }
            progress.Report(new("安装完成。", 100));
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    internal void Uninstall(TranslationComponent component, bool cacheOnly = false)
    {
        using var installationLock = LockInstallation();
        if (cacheOnly)
        {
            DeleteCachedPackages(component);
            return;
        }
        switch (component)
        {
            case TranslationComponent.Runtime:
                if (Directory.Exists(RuntimeRoot)) Directory.Delete(RuntimeRoot, recursive: true);
                break;
            case TranslationComponent.Model: File.Delete(ModelPath); break;
            case TranslationComponent.Dictionary: File.Delete(DictionaryPath); break;
        }
        DeleteCachedPackages(component);
    }

    internal bool HasCachedPackage(TranslationComponent component) => CachePaths(component).Any(File.Exists);

    internal void RemoveInstalledModelCache()
    {
        if (!HasModel || !HasCachedPackage(TranslationComponent.Model)) return;
        using var installationLock = LockInstallation();
        // 升级时清理旧版留下的默认模型副本；锁内复查，避免清除正在重装的下载。
        if (HasModel) DeleteCachedPackages(TranslationComponent.Model);
    }

    private void DeleteCachedPackages(TranslationComponent component)
    {
        if (!Directory.Exists(CacheDirectory)) return;
        foreach (var path in CachePaths(component)) File.Delete(path);
    }

    private IEnumerable<string> CachePaths(TranslationComponent component)
    {
        Asset[] assets = component switch
        {
            TranslationComponent.Runtime => [Cpu, Vulkan],
            TranslationComponent.Model => [Model],
            _ => [Dictionary]
        };
        foreach (var asset in assets)
        {
            var path = Path.Combine(CacheDirectory, asset.Name);
            yield return path;
            yield return path + ".partial";
        }
    }

    internal void OpenModelsFolder()
    {
        Directory.CreateDirectory(Path.Combine(directory, "models"));
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(directory, "models")) { UseShellExecute = true });
    }

    private FileStream LockInstallation()
    {
        Directory.CreateDirectory(directory);
        try
        {
            return new(Path.Combine(directory, ".translation-install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("另一个安装操作正在运行，请完成后重试。", error);
        }
    }

    private async Task InstallModelAsync(string? localPath, string stage,
        IProgress<TranslationInstallProgress> progress, CancellationToken token)
    {
        if (localPath == null)
        {
            // 在线 GGUF 已校验 SHA256，缓存与安装目录同属状态目录，直接发布文件。
            var verified = await GetPackageAsync(Model, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            PublishFile(verified, ModelPath);
            return;
        }

        progress.Report(new("正在导入模型…"));
        var candidate = await ResolvePayloadAsync(localPath, stage, ".gguf", token).ConfigureAwait(false);
        if (candidate == localPath)
        {
            // 仅复制用户直接选中的 GGUF；ZIP 解压内容已在暂存目录，可直接移动。
            candidate = Path.Combine(stage, "model.gguf");
            await CopyAsync(localPath, candidate, token).ConfigureAwait(false);
        }
        using (var stream = File.OpenRead(candidate))
        {
            var magic = new byte[4];
            await stream.ReadExactlyAsync(magic, token).ConfigureAwait(false);
            if (!magic.AsSpan().SequenceEqual("GGUF"u8))
                throw new InvalidDataException("所选模型不是 GGUF 文件。");
        }
        token.ThrowIfCancellationRequested();
        PublishFile(candidate, ModelPath);
    }

    private async Task InstallRuntimeZipAsync(string archive, string staging, string? flavor, CancellationToken token)
    {
        await ExtractAsync(archive, staging, token).ConfigureAwait(false);
        var executables = Directory.GetFiles(staging, "llama-server.exe", SearchOption.AllDirectories);
        if (executables.Length != 1) throw new InvalidDataException("运行时压缩包必须包含一个 llama-server.exe。");
        var payload = Path.GetDirectoryName(executables[0])!;
        flavor ??= File.Exists(Path.Combine(payload, "ggml-vulkan.dll")) ? "vulkan" : "cpu";
        var destination = RuntimeFolder(flavor);
        if (Directory.Exists(destination))
            throw new IOException("该运行时已安装。请先从离线引擎管理卸载，再导入替换。");
        Directory.CreateDirectory(RuntimeRoot);
        token.ThrowIfCancellationRequested();
        Directory.Move(payload, destination);
    }

    private static async Task<string> ResolvePayloadAsync(string path, string stage, string extension, CancellationToken token)
    {
        if (Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)) return path;
        if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"请选择 {extension} 文件或 ZIP 压缩包。");
        var extracted = Path.Combine(stage, "extracted");
        await ExtractAsync(path, extracted, token).ConfigureAwait(false);
        var files = Directory.GetFiles(extracted, "*" + extension, SearchOption.AllDirectories);
        if (extension == ".csv" && files.FirstOrDefault(file => Path.GetFileName(file).Equals("ecdict.csv", StringComparison.OrdinalIgnoreCase)) is { } ecdict)
            return ecdict;
        if (files.Length != 1) throw new InvalidDataException($"压缩包需要包含一个可识别的 {extension} 文件。");
        return files[0];
    }

    private static async Task ExtractAsync(string archive, string stage, CancellationToken token)
    {
        await using var file = File.OpenRead(archive);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 10000 || zip.Entries.Sum(entry => (decimal)entry.Length) > MaxArchiveBytes)
            throw new InvalidDataException("压缩包解压后的体积或文件数过大。");
        await zip.ExtractToDirectoryAsync(stage, cancellationToken: token).ConfigureAwait(false);
    }

    private async Task<string> GetPackageAsync(Asset asset, IProgress<TranslationInstallProgress> progress, CancellationToken token)
    {
        Directory.CreateDirectory(CacheDirectory);
        var path = Path.Combine(CacheDirectory, asset.Name);
        if (File.Exists(path) && await IsVerifiedAsync(path, asset, token).ConfigureAwait(false))
        {
            progress.Report(new("正在使用已校验的缓存包…"));
            return path;
        }

        var temporary = path + ".partial";
        try
        {
            foreach (var url in new[] { asset.Mirror, asset.Official })
            {
                try
                {
                    progress.Report(new(url == asset.Mirror ? "正在通过镜像下载…" : "镜像不可用，正在通过官方源下载…"));
                    await DownloadAsync(url, temporary, progress, token).ConfigureAwait(false);
                    if (!await IsVerifiedAsync(temporary, asset, token).ConfigureAwait(false))
                        throw new InvalidDataException("下载包 SHA256 校验失败。");
                    File.Move(temporary, path, overwrite: true);
                    return path;
                }
                catch (Exception error) when (url == asset.Mirror && !token.IsCancellationRequested
                    && error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    // 镜像的文件必须通过与官方源相同的校验，失败直接回退。
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new IOException("下载长时间无响应，请重试或导入本地安装包。");
                }
            }
            throw new IOException("下载失败。");
        }
        finally { File.Delete(temporary); }
    }

    private static async Task DownloadAsync(string url, string path, IProgress<TranslationInstallProgress> progress, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(IdleTimeout);
        using var response = await Downloads.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        if (total > MaxArchiveBytes) throw new InvalidDataException("下载包超过大小上限。");
        await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        await using var target = File.Create(path);
        var buffer = new byte[128 * 1024];
        long bytes = 0;
        var lastPercent = -1;
        while (await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false) is var count && count > 0)
        {
            bytes += count;
            if (bytes > MaxArchiveBytes) throw new InvalidDataException("下载包超过大小上限。");
            idle.CancelAfter(IdleTimeout);
            await target.WriteAsync(buffer.AsMemory(0, count), idle.Token).ConfigureAwait(false);
            if (total is > 0)
            {
                var percent = (int)Math.Min(100, bytes * 100 / total.Value);
                if (percent == lastPercent) continue;
                lastPercent = percent;
                progress.Report(new($"正在下载 · {bytes / (1024 * 1024)} MB", percent));
            }
        }
    }

    private static async Task<bool> IsVerifiedAsync(string path, Asset asset, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        return hash.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyAsync(string source, string destination, CancellationToken token)
    {
        await using var input = File.OpenRead(source);
        await using var output = File.Create(destination);
        await input.CopyToAsync(output, token).ConfigureAwait(false);
    }

    private static long FileBytes(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
    private static void PublishFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(source, target, overwrite: true);
    }
}
