using System.Net.Security;
using FluentFTP;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Transports.Ftp;

/// <summary>
/// FTPS/FTP implementation of IVirtualFileSystem with TLS certificate verification and Zip-Slip local path hardening.
/// </summary>
public sealed class FtpVirtualFileSystem : IVirtualFileSystem
{
    private readonly AsyncFtpClient _client;
    private readonly bool _verifyCert;
    private bool _disposed;

    public string Scheme => "ftp";
    public string? WorkingDirectory { get; private set; }

    public FtpVirtualFileSystem(string host, int port, string username, string password, bool verifyServerIdentity = true)
    {
        _verifyCert = verifyServerIdentity;
        _client = new AsyncFtpClient(host.Trim(), username, password, port > 0 ? port : 21);
        // Prevent STARTTLS strip / silent plaintext downgrade when server identity verification is active!
        _client.Config.EncryptionMode = port == 990
            ? FtpEncryptionMode.Implicit
            : (verifyServerIdentity ? FtpEncryptionMode.Explicit : FtpEncryptionMode.Auto);
        _client.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
        _client.ValidateCertificate += (_, e) =>
        {
            if (e.PolicyErrors == SslPolicyErrors.None || !_verifyCert)
            {
                e.Accept = true;
            }
        };
    }

    public async Task ConnectIfNeededAsync(CancellationToken ct = default)
    {
        if (!_client.IsConnected)
        {
            await _client.AutoConnect(ct);
            try
            {
                WorkingDirectory = await _client.GetWorkingDirectory(ct);
            }
            catch
            {
                WorkingDirectory = "/";
            }
        }
    }

    public async Task<IReadOnlyList<VfsEntry>> ListDirectoryAsync(string path, CancellationToken ct = default)
    {
        await ConnectIfNeededAsync(ct);
        var target = string.IsNullOrWhiteSpace(path) ? "/" : path;
        var listing = await _client.GetListing(target, ct);

        return listing
            .Where(i => i.Name is not ("." or ".."))
            .Select(i => new VfsEntry(
                i.Name,
                i.FullName,
                i.Type == FtpObjectType.Directory,
                Math.Max(0, i.Size),
                i.Modified == default ? DateTimeOffset.UtcNow : new DateTimeOffset(i.Modified)))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var safeLocal = SecurityValidator.ValidateSafeFilePath(localPath, [], mustExist: true, nameof(localPath));
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Invalid remote FTP path.", nameof(remotePath));
        }

        await ConnectIfNeededAsync(ct);
        IProgress<FtpProgress>? ftpProg = progress is null
            ? null
            : new Progress<FtpProgress>(p => progress.Report(Math.Clamp(p.Progress, 0, 100)));

        await _client.UploadFile(
            safeLocal,
            remotePath,
            FtpRemoteExists.Overwrite,
            createRemoteDir: false,
            verifyOptions: FtpVerify.None,
            progress: ftpProg,
            token: ct);
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var safeLocal = SecurityValidator.ValidateSafeFilePath(localPath, [], mustExist: false, nameof(localPath));
        var parentDir = Path.GetDirectoryName(safeLocal)
            ?? throw new ArgumentException("Local path must include a parent directory.", nameof(localPath));
        _ = SecurityValidator.ValidateSafeDirectoryPath(parentDir, nameof(localPath));

        await ConnectIfNeededAsync(ct);
        Directory.CreateDirectory(parentDir);

        IProgress<FtpProgress>? ftpProg = progress is null
            ? null
            : new Progress<FtpProgress>(p => progress.Report(Math.Clamp(p.Progress, 0, 100)));

        await _client.DownloadFile(
            safeLocal,
            remotePath,
            FtpLocalExists.Overwrite,
            verifyOptions: FtpVerify.None,
            progress: ftpProg,
            token: ct);
    }

    public async Task DeleteAsync(string remotePath, bool isDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath is "/" or "." or "..")
        {
            throw new ArgumentException("Refusing to delete root or relative path.", nameof(remotePath));
        }

        await ConnectIfNeededAsync(ct);
        if (isDirectory) await _client.DeleteDirectory(remotePath, ct);
        else await _client.DeleteFile(remotePath, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            await _client.DisposeAsync();
        }
    }
}
