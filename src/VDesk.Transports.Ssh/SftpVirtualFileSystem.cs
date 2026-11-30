using Renci.SshNet;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Transports.Ssh;

public sealed class SftpVirtualFileSystem : IVirtualFileSystem
{
    private readonly SftpClient _client;
    private bool _disposed;

    public string Scheme => "sftp";

    public SftpVirtualFileSystem(ConnectionInfo connectionInfo, EventHandler<Renci.SshNet.Common.HostKeyEventArgs> hostKeyValidator)
    {
        _client = new SftpClient(connectionInfo);
        _client.HostKeyReceived += hostKeyValidator;
    }

    public async Task ConnectIfNeededAsync(CancellationToken ct = default)
    {
        if (!_client.IsConnected)
        {
            await _client.ConnectAsync(ct);
        }
    }

    public string WorkingDirectory => _client.IsConnected ? _client.WorkingDirectory : "/";

    public async Task<IReadOnlyList<VfsEntry>> ListDirectoryAsync(string path, CancellationToken ct = default)
    {
        await ConnectIfNeededAsync(ct);
        var target = string.IsNullOrWhiteSpace(path) ? _client.WorkingDirectory : path;

        return await Task.Run<IReadOnlyList<VfsEntry>>(() =>
        {
            var items = _client.ListDirectory(target);
            var list = new List<VfsEntry>();
            foreach (var f in items)
            {
                if (f.Name is "." or "..") continue;
                list.Add(new VfsEntry(
                    f.Name,
                    f.FullName,
                    f.IsDirectory,
                    f.Length,
                    new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)));
            }

            return list
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);
    }

    public async Task UploadAsync(string localPath, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var safeLocal = SecurityValidator.ValidateSafeFilePath(localPath, [], mustExist: true, nameof(localPath));
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Invalid remote SFTP path.", nameof(remotePath));
        }

        await ConnectIfNeededAsync(ct);
        await Task.Run(() =>
        {
            using var fs = File.OpenRead(safeLocal);
            var total = Math.Max(1L, fs.Length);
            _client.UploadFile(fs, remotePath, canOverride: true, uploaded =>
            {
                progress?.Report(Math.Clamp((double)uploaded * 100.0 / total, 0, 100));
            });
        }, ct);
    }

    public async Task DownloadAsync(string remotePath, string localPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        // Zip-Slip / Path Traversal defense on target local destination
        var safeLocal = SecurityValidator.ValidateSafeFilePath(localPath, [], mustExist: false, nameof(localPath));
        var parentDir = Path.GetDirectoryName(safeLocal)
            ?? throw new ArgumentException("Local path must include a valid parent directory.", nameof(localPath));
        _ = SecurityValidator.ValidateSafeDirectoryPath(parentDir, nameof(localPath));

        await ConnectIfNeededAsync(ct);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(parentDir);
            var tmpPath = safeLocal + ".part";
            using (var fs = File.Create(tmpPath))
            {
                _client.DownloadFile(remotePath, fs);
            }
            File.Move(tmpPath, safeLocal, overwrite: true);
            progress?.Report(100);
        }, ct);
    }

    public async Task DeleteAsync(string remotePath, bool isDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath is "/" or "." or "..")
        {
            throw new ArgumentException("Refusing to delete root or relative directory.", nameof(remotePath));
        }

        await ConnectIfNeededAsync(ct);
        await Task.Run(() =>
        {
            if (isDirectory) _client.DeleteDirectory(remotePath);
            else _client.DeleteFile(remotePath);
        }, ct);
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            try
            {
                if (_client.IsConnected) _client.Disconnect();
            }
            catch { /* ignore */ }
            _client.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
