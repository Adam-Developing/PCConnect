using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PCConnect.Client;

namespace PCConnect.Companion.Services;

/// <summary>
/// The companion's refresh token, encrypted with DPAPI under the current user.
///
/// The v1 client kept <c>My.Settings.Password</c> — a password-equivalent
/// SHA-256 — in a plaintext user.config, which is S1-04. This stores a rotating
/// refresh token instead, encrypted so that reading the file as another user, or
/// lifting it off a backup, yields nothing.
/// </summary>
public sealed class DpapiTokenStore(ILogger<DpapiTokenStore> logger, string? path = null) : ITokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PCConnect.Companion.v2");

    private readonly string _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCConnect", "session.bin");
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private StoredTokens? _cached;
    private bool _hasCached;

    public async Task<StoredTokens?> ReadAsync(CancellationToken ct = default)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hasCached)
            {
                return _cached;
            }

            if (!File.Exists(_path))
            {
                _cached = null;
                _hasCached = true;
                return null;
            }

            try
            {
                var protectedBytes = await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
                var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
                _cached = JsonSerializer.Deserialize<StoredTokens>(plain);
                _hasCached = true;
                return _cached;
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
            {
                // An unreadable session is a signed-out session, not a crash.
                logger.LogWarning(ex, "The stored session could not be read; signing out");
                _cached = null;
                _hasCached = true;
                return null;
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task WriteAsync(StoredTokens tokens, CancellationToken ct = default)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

            var plain = JsonSerializer.SerializeToUtf8Bytes(tokens);
            try
            {
                var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                await File.WriteAllBytesAsync(_path, protectedBytes, ct).ConfigureAwait(false);
                _cached = tokens;
                _hasCached = true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cached = null;
            _hasCached = true;

            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }
}
