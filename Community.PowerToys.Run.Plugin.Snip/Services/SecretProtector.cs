// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Security.Cryptography;
using System.Text;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Encrypts secrets (the HTTP translator API key) for storage in PowerToys Run
/// <c>settings.json</c> with Windows DPAPI, scope <see cref="DataProtectionScope.CurrentUser"/>.
/// Stored form: <c>dpapi:v1:</c> + Base64 ciphertext. Values without the prefix are legacy
/// plaintext and are accepted as-is (and re-saved encrypted).
/// </summary>
/// <remarks>
/// DPAPI ties the ciphertext to this Windows user on this machine: a settings.json restored on
/// another machine / user cannot be decrypted, and the key must be entered again.
/// </remarks>
internal static class SecretProtector
{
    /// <summary>Marker prefix of an encrypted value.</summary>
    public const string Prefix = "dpapi:v1:";

    // Optional DPAPI entropy: scopes ciphertexts to this purpose.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/HttpApiKey/v1");

    /// <summary>True when <paramref name="stored"/> carries the encrypted-value marker.</summary>
    public static bool IsProtected(string stored)
        => stored != null && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>True when a stored value is non-empty legacy plaintext that should be re-saved encrypted.</summary>
    public static bool NeedsMigration(string stored)
        => !string.IsNullOrEmpty(stored) && !IsProtected(stored);

    /// <summary>
    /// Returns the storage form of <paramref name="plain"/>. Empty stays
    /// empty. The input is always treated as plaintext and encrypted —
    /// even when it happens to start with <see cref="Prefix"/>: a user
    /// token that literally begins with "dpapi:v1:" must not be stored
    /// verbatim (plaintext at rest, and undecryptable on the next load).
    /// Callers therefore pass the known plaintext, never a stored value.
    /// </summary>
    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return plain ?? string.Empty;
        }

        byte[] data = Encoding.UTF8.GetBytes(plain);
        try
        {
            byte[] cipher = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    /// <summary>
    /// Returns the plaintext of a stored value. Legacy plaintext is returned unchanged.
    /// A protected value that cannot be decrypted (other machine / user, corrupted) yields
    /// an empty string and a warning in the plugin log. Callers that would
    /// persist a replacement must use <see cref="TryUnprotect"/> instead, so
    /// a decrypt failure is not mistaken for "no secret stored" and the
    /// original ciphertext silently overwritten.
    /// </summary>
    public static string Unprotect(string stored)
        => TryUnprotect(stored, out string plain) ? plain : string.Empty;

    /// <summary>
    /// Like <see cref="Unprotect"/>, but returns <c>false</c> when a
    /// protected value exists yet cannot be decrypted (settings restored
    /// from another machine / user, or corrupted). Empty and legacy
    /// plaintext values succeed. On failure <paramref name="plain"/> is
    /// empty and the stored ciphertext must be left untouched until the
    /// user explicitly enters or regenerates a replacement.
    /// </summary>
    public static bool TryUnprotect(string stored, out string plain)
    {
        plain = string.Empty;
        if (string.IsNullOrEmpty(stored))
        {
            return true;
        }

        if (!IsProtected(stored))
        {
            plain = stored;
            return true;
        }

        try
        {
            byte[] cipher = Convert.FromBase64String(stored.Substring(Prefix.Length));
            byte[] data = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                plain = Encoding.UTF8.GetString(data);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException
            || ex is PlatformNotSupportedException)
        {
            Log.Warn(
                $"Snip: stored secret could not be decrypted (settings from another machine or user?); keeping the stored value untouched until it is re-entered. {ex.Message}",
                typeof(SecretProtector));
            return false;
        }
    }

    /// <summary>
    /// Like <see cref="Protect"/>, but returns <c>false</c> instead of
    /// throwing when DPAPI encryption fails, so a settings save can omit
    /// the secret patch (leaving the previously stored value in place)
    /// rather than aborting the whole save or writing plaintext.
    /// </summary>
    public static bool TryProtect(string plain, out string stored)
    {
        stored = string.Empty;
        try
        {
            stored = Protect(plain);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            Log.Warn(
                $"Snip: secret could not be DPAPI-encrypted; leaving the previously stored value untouched. {ex.Message}",
                typeof(SecretProtector));
            return false;
        }
    }
}
