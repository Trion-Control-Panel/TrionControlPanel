using System.Security.Cryptography;
using System.Text;

namespace Trion.Core.Services.Update;

/// <summary>
/// Signature check for Trion Control Panel release archives. Releases are signed offline with
/// tools/Trion.ReleaseSigner, using a private key that never touches the repo or the
/// Phoenix server. A compromised Phoenix server or storage node cannot push an update.
///
/// The signed payload binds the archive bytes to its version and OS, so a validly
/// signed but older release cannot be replayed as a downgrade.
///
/// This file is compiled into Trion.Core, Trion.Web.Updater and Trion.ReleaseSigner
/// (linked, not referenced), so keep it dependency-free.
/// </summary>
public static class ReleaseSignature
{
    // Public half of the Trion Control Panel release signing key (RSA-3072).
    // Private half: %USERPROFILE%\.trion\release-signing-key.pem on the release machine.
    public const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA5t7IY/c1WD6cpwY+sQle
        0Tan6rB59EGXy8u9pHWjK9z7/jaK9SbA/E4ebhb3YsWSYOufH16OFUH/C55Ttp0L
        xTyLyiHRgSHvulNIWYCypLetwu2oaJT2AXJ82AMfCwpFuQS80ITXPMsZZ73xWVqG
        LAxkpopXP7SnGTgIqpaZgIOYyObaqHQqYYwXa0h/R5RS3SxumhEhOR/4RcZtCRfN
        bIBTlgw7bK4EkgEGsuhj92SnBH1kqIv9gpPhA6qKHraFZDOApX6xPgt9nRnwVKyS
        VE7/dmidtBgtpc8ol6z0hwhAsgm0Aa0/7rPA1Ef9aNDfwgdT+ijSNcTKwTZFy7dY
        0+W6ArEscy8RZ/tQoNSwozlbGOcOsU4KXnq6BNUSRjcRaOzq7Aply3gS7bPHf47u
        MKuTS5yZknD63xrSTrN5AXqKqpzdlH07Sd7jc3a7bxXzrhco04IABScRnct7bZIa
        iePlCu269a4l6RMyJDH9ujjOXprjohmBJZKWvUMmqFDtAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    /// <summary>The exact bytes that get signed: a fixed prefix, version, OS and the archive's SHA-256.</summary>
    public static byte[] BuildPayload(string version, string os, byte[] archiveSha256) =>
        Encoding.UTF8.GetBytes(
            $"trion-web-release\n{version}\n{os}\n{Convert.ToHexString(archiveSha256).ToLowerInvariant()}\n");

    public static byte[] HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        return SHA256.HashData(fs);
    }

    /// <summary>True only if <paramref name="signatureBase64"/> is a valid signature for this archive, version and OS.</summary>
    public static bool Verify(string archivePath, string version, string os, string? signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64)) return false;

        byte[] signature;
        try   { signature = Convert.FromBase64String(signatureBase64.Trim()); }
        catch (FormatException) { return false; }

        var payload = BuildPayload(version, os, HashFile(archivePath));

        using var rsa = RSA.Create();
        rsa.ImportFromPem(PublicKeyPem);
        return rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }
}
