using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace M57.Core.Data;

/// <summary>
/// 本机软件管理员密码：加盐 PBKDF2-SHA256 保存在 <c>admin_auth.json</c>，不保存明文。
/// 默认目录是 ProgramData\M57TestPlatform，不读取 <c>M57_DATA_DIR</c>。
/// 连续 5 次失败后锁定 30 秒（进程内计数）。
/// </summary>
public sealed class AdminPasswordStore
{
    public const int MinPasswordLength = 6;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int Iterations = 100_000;
    private const int MinimumAcceptedIterations = 10_000;
    private const int LockoutFailures = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed class StoredCredential
    {
        public int Version { get; set; } = 1;
        public string Algorithm { get; set; } = "PBKDF2-SHA256";
        public int Iterations { get; set; } = AdminPasswordStore.Iterations;
        public string Salt { get; set; } = "";
        public string Hash { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private readonly object _gate = new();
    private readonly bool _restrictAcl;
    private readonly Func<DateTimeOffset> _clock;
    private int _failedAttempts;
    private DateTimeOffset? _lockedUntil;

    public string FilePath { get; }

    /// <summary>所有用户可读、仅提升后的管理员可写的默认目录。不跟随结果库的环境变量。</summary>
    public static string DefaultDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "M57TestPlatform");

    public static AdminPasswordStore CreateDefault() => new(DefaultDirectory, restrictAcl: true);

    public AdminPasswordStore(string directory, bool restrictAcl = false, Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Data directory is required.", nameof(directory));
        FilePath = Path.Combine(directory, "admin_auth.json");
        _restrictAcl = restrictAcl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public AdminCredentialState GetState()
    {
        lock (_gate)
            return ReadState(out _);
    }

    public bool HasPassword() => GetState() == AdminCredentialState.Configured;

    public bool IsLockedOut(out TimeSpan remaining)
    {
        lock (_gate)
            return IsLockedUnlocked(out remaining);
    }

    public AdminAuthResult Verify(string? password)
    {
        lock (_gate)
            return VerifyUnlocked(password);
    }

    /// <summary>仅在凭据文件不存在时写入。文件已存在或损坏时拒绝，避免操作员删文件后重设。</summary>
    public AdminAuthResult SetInitialPassword(string? password)
    {
        if (!ValidatePasswordFormat(password))
            return AdminAuthResult.InvalidFormat;
        lock (_gate)
        {
            switch (ReadState(out _))
            {
                case AdminCredentialState.Corrupt:
                    return AdminAuthResult.CredentialCorrupt;
                case AdminCredentialState.Configured:
                    return AdminAuthResult.AlreadyConfigured;
            }

            return WriteUnlocked(CreateCredential(password!));
        }
    }

    /// <summary>先按 <see cref="Verify"/> 的规则校验当前密码（含锁定），通过后再写入新密码。</summary>
    public AdminAuthResult ChangePassword(string? current, string? next)
    {
        lock (_gate)
        {
            var verified = VerifyUnlocked(current);
            if (verified != AdminAuthResult.Success)
                return verified;
            if (!ValidatePasswordFormat(next))
                return AdminAuthResult.InvalidFormat;
            return WriteUnlocked(CreateCredential(next!));
        }
    }

    /// <summary>非空白，且去掉首尾空白后的长度不少于 <see cref="MinPasswordLength"/>。哈希仍使用原始字符串。</summary>
    public static bool ValidatePasswordFormat(string? password) =>
        !string.IsNullOrWhiteSpace(password) && password.Trim().Length >= MinPasswordLength;

    private AdminAuthResult VerifyUnlocked(string? password)
    {
        var state = ReadState(out var cred);
        if (state == AdminCredentialState.NotConfigured)
            return AdminAuthResult.NotConfigured;
        if (state != AdminCredentialState.Configured || cred is null)
            return AdminAuthResult.CredentialCorrupt;
        if (IsLockedUnlocked(out _))
            return AdminAuthResult.LockedOut;
        if (!PasswordMatches(password, cred))
        {
            RegisterFailure();
            return IsLockedUnlocked(out _) ? AdminAuthResult.LockedOut : AdminAuthResult.WrongPassword;
        }

        ClearFailures();
        return AdminAuthResult.Success;
    }

    private bool IsLockedUnlocked(out TimeSpan remaining)
    {
        if (_lockedUntil is not DateTimeOffset until)
        {
            remaining = TimeSpan.Zero;
            return false;
        }

        var now = _clock();
        if (now >= until)
        {
            ClearFailures();
            remaining = TimeSpan.Zero;
            return false;
        }

        remaining = until - now;
        return true;
    }

    private void RegisterFailure()
    {
        _failedAttempts++;
        if (_failedAttempts >= LockoutFailures)
            _lockedUntil = _clock().Add(LockoutDuration);
    }

    private void ClearFailures()
    {
        _failedAttempts = 0;
        _lockedUntil = null;
    }

    private StoredCredential CreateCredential(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return new StoredCredential
        {
            Version = 1,
            Algorithm = "PBKDF2-SHA256",
            Iterations = Iterations,
            Salt = Convert.ToBase64String(salt),
            Hash = Convert.ToBase64String(hash),
            UpdatedAt = _clock(),
        };
    }

    private static bool PasswordMatches(string? password, StoredCredential cred)
    {
        if (string.IsNullOrEmpty(password) || !TryDecode(cred, out var salt, out var expected))
            return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, cred.Iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private AdminCredentialState ReadState(out StoredCredential? cred)
    {
        cred = null;
        if (!File.Exists(FilePath))
            return AdminCredentialState.NotConfigured;
        try
        {
            var parsed = JsonSerializer.Deserialize<StoredCredential>(File.ReadAllText(FilePath));
            if (!IsWellFormed(parsed))
                return AdminCredentialState.Corrupt;
            cred = parsed;
            return AdminCredentialState.Configured;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or SecurityException)
        {
            return AdminCredentialState.Corrupt;
        }
    }

    private static bool IsWellFormed(StoredCredential? cred)
    {
        if (cred is null || cred.Version != 1 || cred.Iterations < MinimumAcceptedIterations)
            return false;
        if (!string.Equals(cred.Algorithm, "PBKDF2-SHA256", StringComparison.Ordinal))
            return false;
        return TryDecode(cred, out _, out _);
    }

    private static bool TryDecode(StoredCredential cred, out byte[] salt, out byte[] hash)
    {
        salt = [];
        hash = [];
        try
        {
            if (string.IsNullOrWhiteSpace(cred.Salt) || string.IsNullOrWhiteSpace(cred.Hash))
                return false;
            salt = Convert.FromBase64String(cred.Salt);
            hash = Convert.FromBase64String(cred.Hash);
            return salt.Length >= 8 && hash.Length >= 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private AdminAuthResult WriteUnlocked(StoredCredential cred)
    {
        var directory = Path.GetDirectoryName(FilePath);
        var temp = FilePath + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(temp, JsonSerializer.Serialize(cred, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            TryDelete(temp);
            return AdminAuthResult.ElevationRequired;
        }
        catch (IOException)
        {
            TryDelete(temp);
            return AdminAuthResult.WriteFailed;
        }

        if (!_restrictAcl || !OperatingSystem.IsWindows())
            return AdminAuthResult.Success;

        try
        {
            ApplyWindowsFileAcl(FilePath);
            return AdminAuthResult.Success;
        }
        catch (Exception)
        {
            TryDelete(FilePath);
            return AdminAuthResult.ElevationRequired;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyWindowsFileAcl(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl));
        security.AddAccessRule(Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl));
        security.AddAccessRule(Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.Read));
        FileSystemAclExtensions.SetAccessControl(new FileInfo(path), security);

        static FileSystemAccessRule Allow(WellKnownSidType sid, FileSystemRights rights) =>
            new(new SecurityIdentifier(sid, null), rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }
}
