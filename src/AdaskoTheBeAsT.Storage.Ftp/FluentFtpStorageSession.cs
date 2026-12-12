using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;

namespace AdaskoTheBeAsT.Storage.Ftp;

internal sealed class FluentFtpStorageSession : IFtpStorageSession
{
    private readonly AsyncFtpClient _client;

    public FluentFtpStorageSession(
        FtpStorageOptions options,
        byte[]? pinnedCertificateSha256)
    {
        var config = new FtpConfig
        {
            EncryptionMode = options.EncryptionMode,
            DataConnectionType = options.DataConnectionType,
            DataConnectionEncryption = options.EncryptionMode != FtpEncryptionMode.None,
            ConnectTimeout = ToMilliseconds(options.ConnectTimeout),
            DataConnectionConnectTimeout = ToMilliseconds(options.DataConnectionTimeout),
            ReadTimeout = ToMilliseconds(options.ReadTimeout),
            DataConnectionReadTimeout = ToMilliseconds(options.ReadTimeout),
        };

        _client = new AsyncFtpClient(
            options.Host,
            new NetworkCredential(options.Username, options.Password),
            options.Port,
            config);

        _client.ValidateCertificate += (
            _,
            e) => ValidateCertificate(e, options, pinnedCertificateSha256);
    }

    public Task ConnectAsync(CancellationToken token) => _client.Connect(token);

    public Task<bool> FileExistsAsync(
        string path,
        CancellationToken token) =>
        _client.FileExists(path, token);

    public Task EnsureDirectoryAsync(
        string directoryPath,
        CancellationToken token) =>
        _client.CreateDirectory(directoryPath, force: true, token);

    public Task<long> GetFileSizeAsync(
        string path,
        CancellationToken token) =>
        _client.GetFileSize(path, defaultValue: -1, token);

    public async Task<DateTimeOffset?> GetModifiedTimeAsync(
        string path,
        CancellationToken token)
    {
        try
        {
            var modified = await _client.GetModifiedTime(path, token).ConfigureAwait(false);
            return modified == DateTime.MinValue
                ? null
                : new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public Task<Stream> OpenWriteAsync(
        string path,
        CancellationToken token) =>
        _client.OpenWrite(path, FtpDataType.Binary, checkIfFileExists: false, token: token);

    public Task<Stream> OpenReadAsync(
        string path,
        long restartPosition,
        long fileSize,
        CancellationToken token) =>
        _client.OpenRead(path, FtpDataType.Binary, restartPosition, checkIfFileExists: false, token: token);

    public async Task CompleteWriteAsync(CancellationToken token)
    {
        var reply = await _client.GetReply(token).ConfigureAwait(false);
        if (!reply.Success)
        {
            throw new IOException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"FTP server rejected transfer completion: {reply.Code} {reply.Message}"));
        }
    }

    public Task<bool> RenameAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite,
        CancellationToken token) =>
        _client.MoveFile(
            sourcePath,
            destinationPath,
            overwrite ? FtpRemoteExists.Overwrite : FtpRemoteExists.Skip,
            token);

    public async Task DeleteIfExistsAsync(
        string path,
        CancellationToken token)
    {
        if (await _client.FileExists(path, token).ConfigureAwait(false))
        {
            await _client.DeleteFile(path, token).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    private static void ValidateCertificate(
        FtpSslValidationEventArgs e,
        FtpStorageOptions options,
        byte[]? pinnedCertificateSha256)
    {
        if (pinnedCertificateSha256 is not null)
        {
            if (e.Certificate is null)
            {
                e.Accept = false;
                return;
            }

            var actual = e.Certificate.GetCertHash(HashAlgorithmName.SHA256);
            e.Accept = CryptographicOperations.FixedTimeEquals(pinnedCertificateSha256, actual);
            return;
        }

        if (options.ValidateCertificate is not null)
        {
            e.Accept = options.ValidateCertificate(e.Certificate, e.Chain, e.PolicyErrors);
            return;
        }

        e.Accept = e.PolicyErrors == SslPolicyErrors.None;
    }

    private static int ToMilliseconds(TimeSpan value) => (int)Math.Clamp(value.TotalMilliseconds, 1, int.MaxValue);
}
