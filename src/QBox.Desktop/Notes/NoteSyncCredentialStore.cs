using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QBox.Core.Notes.Sync;

namespace QBox.Desktop.Notes;

/// <summary>
/// 保存在 Windows 当前用户私有状态区的脱敏凭据模型。
/// </summary>
public sealed record NoteSyncCredentials(
    string Account,
    string AppPassword,
    string AccountFingerprint,
    string MaskedAccount);

/// <summary>
/// 坚果云凭据保护存储（复用 DesktopSettings 的 Windows DPAPI CurrentUser 模式，绝不进入速记库目录、日志或诊断包）。
/// </summary>
public sealed class NoteSyncCredentialStore
{
    private readonly string _credentialPath;

    public NoteSyncCredentialStore(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _credentialPath = Path.Combine(Path.GetFullPath(stateDirectory), "notes-sync-credentials.dpapi");
    }

    internal string StateDirectory => Path.GetDirectoryName(_credentialPath)!;

    public bool HasCredentials => File.Exists(_credentialPath);

    public void Save(string account, string appPassword)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(appPassword);

        var payload = new NoteSyncCredentials(
            account.Trim(),
            appPassword,
            SyncCanonical.ComputeAccountFingerprint(account),
            SyncCanonical.MaskAccount(account));

        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(payload, SyncCanonical.JsonOptions);
        var protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_credentialPath)!);
        var temp = _credentialPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, _credentialPath, overwrite: true);
        }
        finally
        {
            Array.Clear(plainBytes);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public NoteSyncCredentials? Load()
    {
        if (!File.Exists(_credentialPath)) return null;
        try
        {
            var protectedBytes = File.ReadAllBytes(_credentialPath);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            try
            {
                var creds = JsonSerializer.Deserialize<NoteSyncCredentials>(plainBytes, SyncCanonical.JsonOptions);
                if (creds == null || string.IsNullOrWhiteSpace(creds.Account) || string.IsNullOrWhiteSpace(creds.AppPassword))
                    return null;
                return creds;
            }
            finally { Array.Clear(plainBytes); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_credentialPath)) File.Delete(_credentialPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
