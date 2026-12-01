using System.Text;
using System.Text.Json;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using VDesk.Application.Abstractions;
using VDesk.Domain;
using SysCrypto = System.Security.Cryptography;

namespace VDesk.App.Android.Security;

/// <summary>
/// Hardware-backed Android Secret Vault:
/// - Non-exportable 256-bit AES-GCM Key Encryption Key (KEK) inside AndroidKeyStore
/// - Per-credential AES-256-GCM encryption with credentialId bound as AEAD Associated Data (AAD)
/// - Optional PBKDF2-HMAC-SHA512 (600,000 iterations) Master Password + 15-min idle auto-lock + ZeroMemory
/// </summary>
public sealed class AndroidKeystoreVaultService : IVaultService
{
    private const string KeystoreProvider = "AndroidKeyStore";
    private const string KeystoreAlias = "dev.kekodek.vault.kek.v1";
    private const byte BlobVersion = 1;
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int SaltBytes = 16;
    private const int Pbkdf2Iterations = 600_000;

    private static readonly byte[] MasterKeyAad = "Kekodek.AndroidVault.MasterKey.v1"u8.ToArray();

    private readonly string _vaultDir;
    private readonly string _keyMetaPath;
    private readonly TimeSpan _autoLockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private AndroidVaultEnvelope? _envelope;
    private byte[]? _unlockedDek;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private bool _disposed;

    private sealed class AndroidVaultEnvelope
    {
        public string Mode { get; set; } = "keystore"; // "keystore" or "keystore+master"
        public int Iterations { get; set; } = Pbkdf2Iterations;
        public string? SaltBase64 { get; set; }
        public required string KsIvBase64 { get; set; }
        public required string WrappedDekBase64 { get; set; }
    }

    public AndroidKeystoreVaultService(string? vaultDirectory = null, TimeSpan? autoLockTimeout = null)
    {
        _vaultDir = vaultDirectory ?? Path.Combine(AppBranding.DataDirectory, "vault");
        _keyMetaPath = Path.Combine(_vaultDir, "android.vault.key.json");
        _autoLockTimeout = autoLockTimeout ?? TimeSpan.FromMinutes(15);

        Directory.CreateDirectory(_vaultDir);
        EnsureInitializedSync();
    }

    public bool HasMasterPassword
    {
        get
        {
            CheckAutoLock();
            return string.Equals(_envelope?.Mode, "keystore+master", StringComparison.Ordinal);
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
            var nonce = SysCrypto.RandomNumberGenerator.GetBytes(NonceBytes);
            var tag = new byte[TagBytes];
            var cipher = new byte[plainBytes.Length];

            try
            {
                using var aes = new SysCrypto.AesGcm(dek, TagBytes);
                aes.Encrypt(nonce, plainBytes, cipher, tag, aad);
            }
            finally
            {
                SysCrypto.CryptographicOperations.ZeroMemory(plainBytes);
            }

            var payload = new byte[1 + NonceBytes + TagBytes + cipher.Length];
            payload[0] = BlobVersion;
            Buffer.BlockCopy(nonce, 0, payload, 1, NonceBytes);
            Buffer.BlockCopy(tag, 0, payload, 1 + NonceBytes, TagBytes);
            Buffer.BlockCopy(cipher, 0, payload, 1 + NonceBytes + TagBytes, cipher.Length);

            var targetPath = Path.Combine(_vaultDir, $"{safeId}.vsec");
            var tmpPath = targetPath + ".tmp";
            await File.WriteAllBytesAsync(tmpPath, payload, ct);
            File.Move(tmpPath, targetPath, overwrite: true);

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
            var targetPath = Path.Combine(_vaultDir, $"{safeId}.vsec");
            if (!File.Exists(targetPath)) return null;

            var dek = GetActiveDekOrThrow();
            var payload = await File.ReadAllBytesAsync(targetPath, ct);
            if (payload.Length < 1 + NonceBytes + TagBytes || payload[0] != BlobVersion)
            {
                throw new SysCrypto.CryptographicException("Corrupted Android vault blob.");
            }

            var nonce = payload.AsSpan(1, NonceBytes);
            var tag = payload.AsSpan(1 + NonceBytes, TagBytes);
            var cipher = payload.AsSpan(1 + NonceBytes + TagBytes);
            var plain = new byte[cipher.Length];
            var aad = Encoding.UTF8.GetBytes(safeId);

            try
            {
                using var aes = new SysCrypto.AesGcm(dek, TagBytes);
                aes.Decrypt(nonce, cipher, tag, plain, aad);
                _lastActivityUtc = DateTimeOffset.UtcNow;
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                SysCrypto.CryptographicOperations.ZeroMemory(plain);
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
            var targetPath = Path.Combine(_vaultDir, $"{safeId}.vsec");
            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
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
        if (string.IsNullOrEmpty(masterPassword) || masterPassword.Length < 8)
        {
            throw new ArgumentException("Master password must be at least 8 characters.", nameof(masterPassword));
        }

        await _gate.WaitAsync(ct);
        try
        {
            var dek = GetActiveDekOrThrow();
            var salt = SysCrypto.RandomNumberGenerator.GetBytes(SaltBytes);
            var innerWrapped = WrapDekWithMasterPassword(dek, masterPassword, salt, Pbkdf2Iterations);
            var (iv, outerWrapped) = KeystoreEncrypt(innerWrapped);

            _envelope = new AndroidVaultEnvelope
            {
                Mode = "keystore+master",
                Iterations = Pbkdf2Iterations,
                SaltBase64 = Convert.ToBase64String(salt),
                KsIvBase64 = Convert.ToBase64String(iv),
                WrappedDekBase64 = Convert.ToBase64String(outerWrapped)
            };
            await SaveEnvelopeAsync(_envelope, ct);
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DisableMasterPasswordAsync(string currentMasterPassword, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct);
        try
        {
            if (_envelope is null || !HasMasterPassword) return;
            var dek = UnwrapMasterProtectedDek(_envelope, currentMasterPassword);
            var (iv, wrapped) = KeystoreEncrypt(dek);

            WipeUnlockedDek();
            _unlockedDek = dek;
            _envelope = new AndroidVaultEnvelope
            {
                Mode = "keystore",
                KsIvBase64 = Convert.ToBase64String(iv),
                WrappedDekBase64 = Convert.ToBase64String(wrapped)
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
        await _gate.WaitAsync(ct);
        try
        {
            if (_envelope is null) return false;
            if (!string.Equals(_envelope.Mode, "keystore+master", StringComparison.Ordinal))
            {
                return true;
            }

            try
            {
                var dek = UnwrapMasterProtectedDek(_envelope, masterPassword);
                WipeUnlockedDek();
                _unlockedDek = dek;
                _lastActivityUtc = DateTimeOffset.UtcNow;
                return true;
            }
            catch (SysCrypto.CryptographicException)
            {
                return false;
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
            if (HasMasterPassword)
            {
                WipeUnlockedDek();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureInitializedSync()
    {
        if (File.Exists(_keyMetaPath))
        {
            _envelope = JsonSerializer.Deserialize<AndroidVaultEnvelope>(File.ReadAllText(_keyMetaPath))
                        ?? throw new SysCrypto.CryptographicException("Invalid android.vault.key.json.");

            if (string.Equals(_envelope.Mode, "keystore", StringComparison.Ordinal))
            {
                _unlockedDek = KeystoreDecrypt(
                    Convert.FromBase64String(_envelope.KsIvBase64),
                    Convert.FromBase64String(_envelope.WrappedDekBase64));
            }
            return;
        }

        var freshDek = SysCrypto.RandomNumberGenerator.GetBytes(KeyBytes);
        var (iv, wrapped) = KeystoreEncrypt(freshDek);
        _unlockedDek = freshDek;
        _envelope = new AndroidVaultEnvelope
        {
            Mode = "keystore",
            KsIvBase64 = Convert.ToBase64String(iv),
            WrappedDekBase64 = Convert.ToBase64String(wrapped)
        };
        File.WriteAllText(_keyMetaPath, JsonSerializer.Serialize(_envelope, new JsonSerializerOptions { WriteIndented = true }));
    }

    private byte[] GetActiveDekOrThrow()
    {
        CheckAutoLock();
        if (_unlockedDek is null)
        {
            throw new VaultLockedException();
        }
        return _unlockedDek;
    }

    private void CheckAutoLock()
    {
        if ( string.Equals(_envelope?.Mode, "keystore+master", StringComparison.Ordinal) &&
             _unlockedDek is not null &&
             DateTimeOffset.UtcNow - _lastActivityUtc > _autoLockTimeout)
        {
            WipeUnlockedDek();
        }
    }

    private static ISecretKey GetOrCreateHardwareKek()
    {
        var ks = KeyStore.GetInstance(KeystoreProvider)
                 ?? throw new InvalidOperationException("AndroidKeyStore unavailable.");
        ks.Load(null);

        if (!ks.ContainsAlias(KeystoreAlias))
        {
            var kg = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeystoreProvider)
                     ?? throw new InvalidOperationException("KeyGenerator unavailable.");
            var spec = new KeyGenParameterSpec.Builder(
                    KeystoreAlias,
                    KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                .SetBlockModes(KeyProperties.BlockModeGcm)
                .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
                .SetKeySize(256)
                .SetRandomizedEncryptionRequired(true)
                .Build();
            kg.Init(spec);
            return kg.GenerateKey() ?? throw new InvalidOperationException("Failed to generate AndroidKeyStore KEK.");
        }

        var entry = ks.GetEntry(KeystoreAlias, null) as KeyStore.SecretKeyEntry
                    ?? throw new InvalidOperationException("AndroidKeyStore entry is not a SecretKeyEntry.");
        return entry.SecretKey ?? throw new InvalidOperationException("AndroidKeyStore SecretKey is null.");
    }

    private static (byte[] Iv, byte[] Ciphertext) KeystoreEncrypt(byte[] plaintext)
    {
        var kek = GetOrCreateHardwareKek();
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")
                           ?? throw new InvalidOperationException("AES/GCM/NoPadding cipher unavailable.");
        cipher.Init(Javax.Crypto.CipherMode.EncryptMode, kek);
        var iv = cipher.GetIV() ?? throw new InvalidOperationException("AndroidKeyStore cipher IV missing.");
        var ctBytes = cipher.DoFinal(plaintext) ?? throw new SysCrypto.CryptographicException("KeyStore encrypt failed.");
        return (iv, ctBytes);
    }

    private static byte[] KeystoreDecrypt(byte[] iv, byte[] ciphertext)
    {
        var kek = GetOrCreateHardwareKek();
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")
                           ?? throw new InvalidOperationException("AES/GCM/NoPadding cipher unavailable.");
        using var spec = new GCMParameterSpec(128, iv);
        cipher.Init(Javax.Crypto.CipherMode.DecryptMode, kek, spec);
        return cipher.DoFinal(ciphertext) ?? throw new SysCrypto.CryptographicException("KeyStore decrypt failed.");
    }

    private static byte[] WrapDekWithMasterPassword(byte[] dek, string password, byte[] salt, int iterations)
    {
        var pwBytes = Encoding.UTF8.GetBytes(password);
        var mk = SysCrypto.Rfc2898DeriveBytes.Pbkdf2(pwBytes, salt, iterations, SysCrypto.HashAlgorithmName.SHA512, KeyBytes);
        SysCrypto.CryptographicOperations.ZeroMemory(pwBytes);

        var nonce = SysCrypto.RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        var cipher = new byte[dek.Length];
        try
        {
            using var aes = new SysCrypto.AesGcm(mk, TagBytes);
            aes.Encrypt(nonce, dek, cipher, tag, MasterKeyAad);
        }
        finally
        {
            SysCrypto.CryptographicOperations.ZeroMemory(mk);
        }

        var combined = new byte[NonceBytes + TagBytes + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceBytes);
        Buffer.BlockCopy(tag, 0, combined, NonceBytes, TagBytes);
        Buffer.BlockCopy(cipher, 0, combined, NonceBytes + TagBytes, cipher.Length);
        return combined;
    }

    private static byte[] UnwrapMasterProtectedDek(AndroidVaultEnvelope env, string password)
    {
        var innerWrapped = KeystoreDecrypt(
            Convert.FromBase64String(env.KsIvBase64),
            Convert.FromBase64String(env.WrappedDekBase64));

        if (innerWrapped.Length < NonceBytes + TagBytes + KeyBytes || string.IsNullOrEmpty(env.SaltBase64))
        {
            throw new SysCrypto.CryptographicException("Malformed master-wrapped DEK.");
        }

        var salt = Convert.FromBase64String(env.SaltBase64);
        var pwBytes = Encoding.UTF8.GetBytes(password);
        var mk = SysCrypto.Rfc2898DeriveBytes.Pbkdf2(pwBytes, salt, env.Iterations, SysCrypto.HashAlgorithmName.SHA512, KeyBytes);
        SysCrypto.CryptographicOperations.ZeroMemory(pwBytes);

        var dek = new byte[innerWrapped.Length - NonceBytes - TagBytes];
        try
        {
            using var aes = new SysCrypto.AesGcm(mk, TagBytes);
            aes.Decrypt(
                innerWrapped.AsSpan(0, NonceBytes),
                innerWrapped.AsSpan(NonceBytes + TagBytes),
                innerWrapped.AsSpan(NonceBytes, TagBytes),
                dek,
                MasterKeyAad);
            return dek;
        }
        catch
        {
            SysCrypto.CryptographicOperations.ZeroMemory(dek);
            throw;
        }
        finally
        {
            SysCrypto.CryptographicOperations.ZeroMemory(mk);
            SysCrypto.CryptographicOperations.ZeroMemory(innerWrapped);
        }
    }

    private async Task SaveEnvelopeAsync(AndroidVaultEnvelope env, CancellationToken ct)
    {
        var tmp = _keyMetaPath + ".tmp";
        var json = JsonSerializer.Serialize(env, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(tmp, json, ct);
        File.Move(tmp, _keyMetaPath, overwrite: true);
    }

    private void WipeUnlockedDek()
    {
        if (_unlockedDek is not null)
        {
            SysCrypto.CryptographicOperations.ZeroMemory(_unlockedDek);
            _unlockedDek = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WipeUnlockedDek();
        _gate.Dispose();
    }
}
