using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Infrastructure.Windows;

/// <summary>
/// Defense-in-depth Windows secret vault:
/// - Per-credential AES-256-GCM encryption with credentialId bound as AAD (prevents file-swap attacks)
/// - 256-bit DEK wrapped by Windows DPAPI (CurrentUser) by default
/// - Optional Master Password mode: PBKDF2-HMAC-SHA512 (600,000 iterations) + AES-256-GCM + DPAPI outer wrap + idle auto-lock
/// - Strict NTFS ACLs (inheritance stripped) & immediate memory zeroing (CryptographicOperations.ZeroMemory)
/// </summary>
public sealed class WindowsVaultService : IVaultService
{
    private const byte BlobVersion = 1;
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int SaltBytes = 16;
    private const int Pbkdf2Iterations = 600_000;

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes($"Kekodek.Vault.DPAPI.v1:{AppBranding.AppId}");
    private static readonly byte[] LegacyDpapiEntropy = Encoding.UTF8.GetBytes($"VDesk.Vault.DPAPI.v1:{AppBranding.LegacyAppId}");
    private static readonly byte[] LegacyDpapiEntropySameAppId = Encoding.UTF8.GetBytes($"VDesk.Vault.DPAPI.v1:{AppBranding.AppId}");
    private static readonly byte[] MasterKeyAad = "Kekodek.Vault.MasterKey.v1"u8.ToArray();
    private static readonly byte[] LegacyMasterKeyAad = "VDesk.Vault.MasterKey.v1"u8.ToArray();

    private readonly string _vaultDir;
    private readonly string _keyMetaPath;
    private readonly TimeSpan _autoLockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private VaultKeyEnvelope? _envelope;
    private byte[]? _unlockedDek;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private bool _disposed;

    private sealed class VaultKeyEnvelope
    {
        public string Mode { get; set; } = "dpapi"; // "dpapi" or "dpapi+master"
        public int Iterations { get; set; } = Pbkdf2Iterations;
        public string? SaltBase64 { get; set; }
        public required string WrappedDekBase64 { get; set; }
    }

    public WindowsVaultService(string? vaultDirectory = null, TimeSpan? autoLockTimeout = null)
    {
        _vaultDir = vaultDirectory ?? Path.Combine(AppBranding.DataDirectory, "vault");
        _keyMetaPath = Path.Combine(_vaultDir, "vault.key.json");
        _autoLockTimeout = autoLockTimeout ?? TimeSpan.FromMinutes(15);

        NtfsAclHardener.HardenDirectory(_vaultDir);
        EnsureInitializedSync();
    }

    public bool HasMasterPassword
    {
        get
        {
            CheckAutoLock();
            return string.Equals(_envelope?.Mode, "dpapi+master", StringComparison.Ordinal);
        }
    }

    public bool IsLocked
    {
        get
        {
            CheckAutoLock();
            return HasMasterPassword && _unlockedDek is null;
        }
    }

    public async Task SetSecretAsync(string credentialId, string secret, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var safeId = SecurityValidator.ValidateCredentialId(credentialId);
        ArgumentNullException.ThrowIfNull(secret);

        await _gate.WaitAsync(ct);
        try
        {
            var dek = GetActiveDekOrThrow();
            var plainBytes = Encoding.UTF8.GetBytes(secret);
            var aad = Encoding.UTF8.GetBytes(safeId);
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var tag = new byte[TagBytes];
            var cipher = new byte[plainBytes.Length];

            try
            {
                using var aes = new AesGcm(dek, TagBytes);
                aes.Encrypt(nonce, plainBytes, cipher, tag, aad);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }

            var payload = new byte[1 + NonceBytes + TagBytes + cipher.Length];
            payload[0] = BlobVersion;
            Buffer.BlockCopy(nonce, 0, payload, 1, NonceBytes);
            Buffer.BlockCopy(tag, 0, payload, 1 + NonceBytes, TagBytes);
            Buffer.BlockCopy(cipher, 0, payload, 1 + NonceBytes + TagBytes, cipher.Length);

            var targetPath = GetSecretFilePath(safeId);
            var tmpPath = targetPath + ".tmp";
            await File.WriteAllBytesAsync(tmpPath, payload, ct);
            NtfsAclHardener.HardenFile(tmpPath);
            File.Move(tmpPath, targetPath, overwrite: true);
            NtfsAclHardener.HardenFile(targetPath);

            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetSecretAsync(string credentialId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var safeId = SecurityValidator.ValidateCredentialId(credentialId);

        await _gate.WaitAsync(ct);
        try
        {
            var dek = GetActiveDekOrThrow();
            var targetPath = GetSecretFilePath(safeId);
            if (!File.Exists(targetPath))
            {
                return null;
            }

            var info = new FileInfo(targetPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new CryptographicException("Vault secret file cannot be a symbolic link or reparse point.");
            }

            var payload = await File.ReadAllBytesAsync(targetPath, ct);
            if (payload.Length < 1 + NonceBytes + TagBytes || payload[0] != BlobVersion)
            {
                throw new CryptographicException("Malformed or unsupported vault secret blob.");
            }

            var nonce = payload.AsSpan(1, NonceBytes);
            var tag = payload.AsSpan(1 + NonceBytes, TagBytes);
            var cipher = payload.AsSpan(1 + NonceBytes + TagBytes);
            var plainBytes = new byte[cipher.Length];
            var aad = Encoding.UTF8.GetBytes(safeId);

            try
            {
                using var aes = new AesGcm(dek, TagBytes);
                aes.Decrypt(nonce, cipher, tag, plainBytes, aad);
                _lastActivityUtc = DateTimeOffset.UtcNow;
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteSecretAsync(string credentialId, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var safeId = SecurityValidator.ValidateCredentialId(credentialId);

        await _gate.WaitAsync(ct);
        try
        {
            var path = GetSecretFilePath(safeId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnableMasterPasswordAsync(string masterPassword, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateMasterPasswordStrength(masterPassword);

        await _gate.WaitAsync(ct);
        try
        {
            var dek = GetActiveDekOrThrow();
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var kek = DeriveKek(masterPassword, salt, Pbkdf2Iterations);
            try
            {
                var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
                var tag = new byte[TagBytes];
                var cipherDek = new byte[KeyBytes];
                using (var aes = new AesGcm(kek, TagBytes))
                {
                    aes.Encrypt(nonce, dek, cipherDek, tag, MasterKeyAad);
                }

                var inner = new byte[NonceBytes + TagBytes + KeyBytes];
                Buffer.BlockCopy(nonce, 0, inner, 0, NonceBytes);
                Buffer.BlockCopy(tag, 0, inner, NonceBytes, TagBytes);
                Buffer.BlockCopy(cipherDek, 0, inner, NonceBytes + TagBytes, KeyBytes);

                var dpapiWrapped = ProtectedData.Protect(inner, DpapiEntropy, DataProtectionScope.CurrentUser);
                CryptographicOperations.ZeroMemory(inner);

                _envelope = new VaultKeyEnvelope
                {
                    Mode = "dpapi+master",
                    Iterations = Pbkdf2Iterations,
                    SaltBase64 = Convert.ToBase64String(salt),
                    WrappedDekBase64 = Convert.ToBase64String(dpapiWrapped)
                };
                await SaveEnvelopeAsync(_envelope, ct);
                _lastActivityUtc = DateTimeOffset.UtcNow;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisableMasterPasswordAsync(string currentMasterPassword, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await UnlockAsync(currentMasterPassword, ct))
        {
            throw new CryptographicException("Current master password verification failed.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            var dek = GetActiveDekOrThrow();
            var dpapiWrapped = ProtectedData.Protect(dek, DpapiEntropy, DataProtectionScope.CurrentUser);
            _envelope = new VaultKeyEnvelope
            {
                Mode = "dpapi",
                Iterations = 0,
                SaltBase64 = null,
                WrappedDekBase64 = Convert.ToBase64String(dpapiWrapped)
            };
            await SaveEnvelopeAsync(_envelope, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> UnlockAsync(string masterPassword, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(masterPassword)) return false;

        await _gate.WaitAsync(ct);
        try
        {
            EnsureEnvelopeLoaded();
            if (_envelope is null) return false;

            if (!string.Equals(_envelope.Mode, "dpapi+master", StringComparison.Ordinal))
            {
                _unlockedDek ??= UnwrapDpapiOnly(_envelope);
                _lastActivityUtc = DateTimeOffset.UtcNow;
                return true;
            }

            if (string.IsNullOrEmpty(_envelope.SaltBase64))
            {
                throw new CryptographicException("Corrupted vault key metadata.");
            }

            var salt = Convert.FromBase64String(_envelope.SaltBase64);
            var dpapiOuter = Convert.FromBase64String(_envelope.WrappedDekBase64);
            var inner = UnprotectWithLegacyFallback(dpapiOuter);
            if (inner.Length != NonceBytes + TagBytes + KeyBytes)
            {
                CryptographicOperations.ZeroMemory(inner);
                throw new CryptographicException("Invalid wrapped key length.");
            }

            var kek = DeriveKek(masterPassword, salt, _envelope.Iterations > 0 ? _envelope.Iterations : Pbkdf2Iterations);
            var candidateDek = new byte[KeyBytes];
            try
            {
                using var aes = new AesGcm(kek, TagBytes);
                try
                {
                    aes.Decrypt(
                        inner.AsSpan(0, NonceBytes),
                        inner.AsSpan(NonceBytes + TagBytes, KeyBytes),
                        inner.AsSpan(NonceBytes, TagBytes),
                        candidateDek,
                        MasterKeyAad);
                }
                catch (AuthenticationTagMismatchException)
                {
                    aes.Decrypt(
                        inner.AsSpan(0, NonceBytes),
                        inner.AsSpan(NonceBytes + TagBytes, KeyBytes),
                        inner.AsSpan(NonceBytes, TagBytes),
                        candidateDek,
                        LegacyMasterKeyAad);
                }

                WipeUnlockedDek();
                _unlockedDek = candidateDek;
                _lastActivityUtc = DateTimeOffset.UtcNow;
                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
                CryptographicOperations.ZeroMemory(candidateDek);
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(inner);
                CryptographicOperations.ZeroMemory(kek);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Lock()
    {
        _gate.Wait();
        try
        {
            WipeUnlockedDek();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WipeUnlockedDek();
        _gate.Dispose();
    }

    private void EnsureInitializedSync()
    {
        EnsureEnvelopeLoaded();
        if (_envelope is not null) return;

        var dek = RandomNumberGenerator.GetBytes(KeyBytes);
        var wrapped = ProtectedData.Protect(dek, DpapiEntropy, DataProtectionScope.CurrentUser);
        _envelope = new VaultKeyEnvelope
        {
            Mode = "dpapi",
            Iterations = 0,
            WrappedDekBase64 = Convert.ToBase64String(wrapped)
        };

        var json = JsonSerializer.Serialize(_envelope, new JsonSerializerOptions { WriteIndented = true });
        var tmp = _keyMetaPath + ".tmp";
        File.WriteAllText(tmp, json, Encoding.UTF8);
        NtfsAclHardener.HardenFile(tmp);
        File.Move(tmp, _keyMetaPath, overwrite: true);
        NtfsAclHardener.HardenFile(_keyMetaPath);

        _unlockedDek = dek;
        _lastActivityUtc = DateTimeOffset.UtcNow;
    }

    private void EnsureEnvelopeLoaded()
    {
        if (_envelope is not null || !File.Exists(_keyMetaPath)) return;
        var json = File.ReadAllText(_keyMetaPath, Encoding.UTF8);
        _envelope = JsonSerializer.Deserialize<VaultKeyEnvelope>(json);
    }

    private async Task SaveEnvelopeAsync(VaultKeyEnvelope env, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(env, new JsonSerializerOptions { WriteIndented = true });
        var tmp = _keyMetaPath + ".tmp";
        await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, ct);
        NtfsAclHardener.HardenFile(tmp);
        File.Move(tmp, _keyMetaPath, overwrite: true);
        NtfsAclHardener.HardenFile(_keyMetaPath);
    }

    private byte[] GetActiveDekOrThrow()
    {
        CheckAutoLock();
        EnsureEnvelopeLoaded();
        if (_envelope is null)
        {
            throw new InvalidOperationException("Vault key envelope is missing.");
        }

        if (string.Equals(_envelope.Mode, "dpapi+master", StringComparison.Ordinal))
        {
            if (_unlockedDek is null)
            {
                throw new VaultLockedException();
            }

            return _unlockedDek;
        }

        _unlockedDek ??= UnwrapDpapiOnly(_envelope);
        return _unlockedDek;
    }

    private static byte[] UnwrapDpapiOnly(VaultKeyEnvelope env)
    {
        var wrapped = Convert.FromBase64String(env.WrappedDekBase64);
        return UnprotectWithLegacyFallback(wrapped);
    }

    private static byte[] UnprotectWithLegacyFallback(byte[] wrapped)
    {
        try
        {
            return ProtectedData.Unprotect(wrapped, DpapiEntropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            try
            {
                return ProtectedData.Unprotect(wrapped, LegacyDpapiEntropy, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                return ProtectedData.Unprotect(wrapped, LegacyDpapiEntropySameAppId, DataProtectionScope.CurrentUser);
            }
        }
    }

    private void CheckAutoLock()
    {
        if (_unlockedDek is not null &&
            string.Equals(_envelope?.Mode, "dpapi+master", StringComparison.Ordinal) &&
            DateTimeOffset.UtcNow - _lastActivityUtc > _autoLockTimeout)
        {
            WipeUnlockedDek();
        }
    }

    private void WipeUnlockedDek()
    {
        if (_unlockedDek is not null)
        {
            CryptographicOperations.ZeroMemory(_unlockedDek);
            _unlockedDek = null;
        }
    }

    private string GetSecretFilePath(string safeId) => Path.Combine(_vaultDir, $"{safeId}.vsec");

    private static byte[] DeriveKek(string masterPassword, byte[] salt, int iterations)
    {
        var pwdBytes = Encoding.UTF8.GetBytes(masterPassword);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(pwdBytes, salt, iterations, HashAlgorithmName.SHA512, KeyBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwdBytes);
        }
    }

    private static void ValidateMasterPasswordStrength(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            throw new ArgumentException("Master password must be at least 8 characters long.", nameof(password));
        }
    }
}
