using System.Security.Cryptography;
using Trion.Core.Services.Update;

// Trion.ReleaseSigner -- run on the release machine only.
//
//   keygen [--key <path>]                                     create the signing key (once)
//   sign   --archive <file> --version <v> --os <windows|windows-setup|linux|linux-setup> [--key <path>]
//
// Key path defaults to $TRION_RELEASE_SIGNING_KEY, else ~/.trion/release-signing-key.pem.
// Back that file up somewhere offline: losing it means installed copies can no longer
// be updated; leaking it means anyone can push updates to them.

var command = args.FirstOrDefault();
var keyPath = GetArg("--key")
           ?? Environment.GetEnvironmentVariable("TRION_RELEASE_SIGNING_KEY")
           ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".trion", "release-signing-key.pem");

switch (command)
{
    case "keygen": return KeyGen();
    case "sign":   return Sign();
    default:
        Console.Error.WriteLine("Usage: Trion.ReleaseSigner keygen [--key <path>]");
        Console.Error.WriteLine("       Trion.ReleaseSigner sign --archive <file> --version <v> --os <windows|windows-setup|linux|linux-setup> [--key <path>]");
        return 2;
}

int KeyGen()
{
    if (File.Exists(keyPath))
    {
        Console.Error.WriteLine($"Refusing to overwrite the existing key at {keyPath}.");
        return 1;
    }

    Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
    using var rsa = RSA.Create(3072);
    File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

    Console.WriteLine($"Private key written to {keyPath} -- back it up offline, never commit it.");
    Console.WriteLine("Paste this public key into ReleaseSignature.PublicKeyPem:");
    Console.WriteLine(rsa.ExportSubjectPublicKeyInfoPem());
    return 0;
}

int Sign()
{
    var archive = GetArg("--archive");
    var version = GetArg("--version");
    var os      = GetArg("--os");

    if (archive is null || version is null || os is not ("windows" or "windows-setup" or "linux" or "linux-setup"))
    {
        Console.Error.WriteLine("sign needs --archive, --version and --os windows|windows-setup|linux|linux-setup.");
        return 2;
    }
    if (!File.Exists(keyPath))
    {
        Console.Error.WriteLine($"No signing key at {keyPath}. Set TRION_RELEASE_SIGNING_KEY or run keygen.");
        return 1;
    }

    using var rsa = RSA.Create();
    rsa.ImportFromPem(File.ReadAllText(keyPath));

    var payload   = ReleaseSignature.BuildPayload(version, os, ReleaseSignature.HashFile(archive));
    var signature = Convert.ToBase64String(
        rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));

    // Catch a key that doesn't match the public key compiled into Trion before it ships.
    if (!ReleaseSignature.Verify(archive, version, os, signature))
    {
        Console.Error.WriteLine("Signed, but the signature does not verify against ReleaseSignature.PublicKeyPem -- wrong key?");
        return 1;
    }

    File.WriteAllText(archive + ".sig", signature);
    Console.WriteLine($"Wrote {archive}.sig");
    return 0;
}

string? GetArg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
