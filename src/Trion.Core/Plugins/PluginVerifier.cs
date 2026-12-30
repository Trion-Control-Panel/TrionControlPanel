using System.Security.Cryptography;

namespace Trion.Core.Plugins;

/// <summary>
/// Verifies RSA-PKCS1v15-SHA256 signatures produced by the Phoenix server
/// at plugin upload time.  The matching private key lives only on the Phoenix
/// server and is never distributed.
/// </summary>
public static class PluginVerifier
{
    // Public key generated for the Trion plugin store.
    // The corresponding private key is stored at PLUGIN_SIGNING_KEY_PATH on the Phoenix server.
    private const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA0xh9OhOXGtSAylZCvA1f
        IYGsgYaYsP0uMh0Enbyl/iFL2SI4ho8x3EZdJGnSqIXGjlGyUk+bXufMGasOwX5H
        pJ0hscRtiiG+0L5oM9ChxyShklA2o/j6iuImAELWI4gzGISQsUXEhcfYZZRkf3VG
        wuOTw/P7dhZkgog4M/8B75MAYoifan7z2JXFsk9v+rZk14nUdLrLrYC6x/SOxZto
        hRKY8N2oHs+pLImBYYTxaGP+/2NBlluQz6dlT792jTlbb15REgwImfGiOUcoxvZw
        Wu3Uw5UBiH1feSymIcnoUIEplWDK5CV79Q6ZxgU5eJ9GgsKn+d5Qwf4enAG8CmKD
        O+be8CqMUlcANHBJUQZxdSV2FzF/bBEGYZFgAPX5hyqQ2IvalALI/Zp3ZW4++Bc0
        5mjXKyJKgWMaBEtultTHNdiVnjQs2vHH37oRC2lNr4ClRePWOq+T3+PmAQyuy109
        9cbvqwLEtm1dir5qeInSSGQ6sOHTJxDmWbbela9lEYndAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    /// <summary>Verifies <paramref name="signature"/> against <paramref name="dllBytes"/>.</summary>
    public static bool Verify(byte[] dllBytes, byte[] signature)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(PublicKeyPem);
        return rsa.VerifyData(dllBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    /// <summary>
    /// Verifies a DLL file using its companion <c>.sig</c> file (base64 signature).
    /// Returns false if the .sig file is missing.
    /// </summary>
    public static bool VerifyFile(string dllPath)
    {
        var sigPath = dllPath + ".sig";
        if (!File.Exists(sigPath)) return false;

        try
        {
            var dllBytes = File.ReadAllBytes(dllPath);
            var sigBytes = Convert.FromBase64String(File.ReadAllText(sigPath).Trim());
            return Verify(dllBytes, sigBytes);
        }
        catch
        {
            return false;
        }
    }
}
