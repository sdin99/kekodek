using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using VDesk.Domain;

namespace VDesk.Transports.Ssh;

public static class SshAuthBuilder
{
    public static string? DetectDefaultUserSshKeyPath()
    {
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        string[] names = ["id_ed25519", "id_ecdsa", "id_rsa"];
        foreach (var n in names)
        {
            var full = Path.Combine(sshDir, n);
            if (File.Exists(full))
            {
                return $"~/.ssh/{n}";
            }
        }
        return null;
    }

    public static string ExpandKeyPath(string rawPath)
    {
        var trimmed = rawPath.Trim().Trim('"');
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, trimmed[2..]);
        }
        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    public static bool CanConnectWithoutPrompt(ConnectionNode node, string? vaultSecret) =>
        !string.IsNullOrEmpty(vaultSecret) || !string.IsNullOrWhiteSpace(node.PrivateKeyPath);

    public static (ConnectionInfo Info, List<IDisposable> Disposables) BuildConnectionInfo(
        ConnectionNode node,
        string? secretOrPassphraseOrPem,
        string? overrideKeyFilePath = null)
    {
        var username = string.IsNullOrWhiteSpace(node.Username) ? Environment.UserName : node.Username.Trim();
        var port = node.Port > 0 ? node.Port : 22;
        var methods = new List<AuthenticationMethod>();
        var disposables = new List<IDisposable>();

        // 1. Direct PEM / OpenSSH Private Key stored encrypted inside VDesk Vault (in-memory only, zero disk touch!)
        if (!string.IsNullOrWhiteSpace(secretOrPassphraseOrPem) &&
            secretOrPassphraseOrPem.TrimStart().StartsWith("-----BEGIN ", StringComparison.Ordinal))
        {
            var ms = new MemoryStream(Encoding.UTF8.GetBytes(secretOrPassphraseOrPem));
            disposables.Add(ms);
            var pk = new PrivateKeyFile(ms);
            disposables.Add(pk);
            methods.Add(new PrivateKeyAuthenticationMethod(username, pk));
        }
        else
        {
            // 2. SSH Private Key File Path (e.g., ~/.ssh/id_ed25519, ~/.ssh/id_rsa, C:\keys\server.pem)
            var rawKeyPath = !string.IsNullOrWhiteSpace(overrideKeyFilePath) ? overrideKeyFilePath : node.PrivateKeyPath;
            if (!string.IsNullOrWhiteSpace(rawKeyPath))
            {
                var fullKeyPath = ExpandKeyPath(rawKeyPath);
                if (!File.Exists(fullKeyPath))
                {
                    throw new FileNotFoundException($"SSH private key file not found: {fullKeyPath}");
                }

                var fileInfo = new FileInfo(fullKeyPath);
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("SSH private key file cannot be a symlink or reparse point.");
                }

                PrivateKeyFile pk;
                if (!string.IsNullOrEmpty(secretOrPassphraseOrPem))
                {
                    try
                    {
                        pk = new PrivateKeyFile(fullKeyPath, secretOrPassphraseOrPem);
                    }
                    catch (SshPassPhraseNullOrEmptyException)
                    {
                        throw;
                    }
                    catch
                    {
                        pk = new PrivateKeyFile(fullKeyPath);
                    }
                }
                else
                {
                    pk = new PrivateKeyFile(fullKeyPath);
                }

                disposables.Add(pk);
                methods.Add(new PrivateKeyAuthenticationMethod(username, pk));
            }

            // 3. Password + Keyboard-Interactive Authentication (if password/secret provided)
            if (!string.IsNullOrEmpty(secretOrPassphraseOrPem))
            {
                methods.Add(new PasswordAuthenticationMethod(username, secretOrPassphraseOrPem));

                var kbd = new KeyboardInteractiveAuthenticationMethod(username);
                kbd.AuthenticationPrompt += (_, args) =>
                {
                    foreach (var prompt in args.Prompts)
                    {
                        prompt.Response = secretOrPassphraseOrPem;
                    }
                };
                methods.Add(kbd);
            }
        }

        if (methods.Count == 0)
        {
            throw new InvalidOperationException("Provide an SSH private key or password to authenticate.");
        }

        var connInfo = new ConnectionInfo(node.Host.Trim(), port, username, [.. methods])
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        // Prioritize hardware-accelerated AEAD ciphers (AES-GCM / ChaCha20) and fast Curve25519 KEX
        // to minimize SSH handshake time and per-keystroke packet MAC/cipher latency.
        PrioritizeAlgorithms(connInfo.Encryptions,
            "aes128-gcm@openssh.com",
            "aes256-gcm@openssh.com",
            "chacha20-poly1305@openssh.com",
            "aes128-ctr",
            "aes256-ctr");

        PrioritizeAlgorithms(connInfo.KeyExchangeAlgorithms,
            "curve25519-sha256",
            "curve25519-sha256@libssh.org",
            "ecdh-sha2-nistp256");

        return (connInfo, disposables);
    }

    private static void PrioritizeAlgorithms<TValue>(IDictionary<string, TValue> dict, params ReadOnlySpan<string> preferredKeys)
    {
        if (dict is null || dict.Count <= 1 || dict.IsReadOnly) return;

        var snapshot = dict.ToList();
        dict.Clear();

        foreach (var key in preferredKeys)
        {
            var idx = snapshot.FindIndex(kv => string.Equals(kv.Key, key, StringComparison.Ordinal));
            if (idx >= 0)
            {
                dict[snapshot[idx].Key] = snapshot[idx].Value;
                snapshot.RemoveAt(idx);
            }
        }

        foreach (var kv in snapshot)
        {
            dict[kv.Key] = kv.Value;
        }
    }
}
