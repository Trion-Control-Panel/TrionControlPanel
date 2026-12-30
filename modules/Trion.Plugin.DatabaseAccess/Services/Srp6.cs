using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Trion.Plugin.DatabaseAccess.Services;

#pragma warning disable CA5350, CA5351  // SHA1/SHA256 used intentionally for SRP6 protocol

/// <summary>
/// SRP6 verifier / password-hash computation for every supported auth schema.
/// Moved here from the host (Trion.Core), so everything about the cores' password formats is in this module.
/// </summary>
internal static class Srp6
{
    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Legacy SHA-1 SRP6 -- AzerothCore / TrinityCore 3.3.5a.
    /// N is the 32-byte WoW safe prime, g = 7.
    /// </summary>
    public static class LegacySha1
    {
        private const int G = 7;
        private static readonly BigInteger N = new(
            Convert.FromHexString("894B645E89E1535BBDAD5B8B290650530801B18EBFBF5E8FAB3C82872A3E9BB7"),
            isUnsigned: true, isBigEndian: true);

        public static byte[] CreateVerifier(string username, string password, byte[] salt)
        {
            var h = SHA1.HashData(
                Encoding.UTF8.GetBytes(
                    $"{username}:{password}".ToUpper(CultureInfo.InvariantCulture)));

            var x = new BigInteger(SHA1.HashData([.. salt, .. h]), isUnsigned: true);
            // Exactly the 32 bytes the binary(32) column holds: no sign byte, zeros filled in at the top
            var v = BigInteger.ModPow(G, x, N).ToByteArray(isUnsigned: true, isBigEndian: false);
            if (v.Length < 32) Array.Resize(ref v, 32);
            return v;
        }
    }

    /// <summary>
    /// TrinityCore 4.x / CypherCore -- Battle.net SRP6v2.
    /// PBKDF2-HMAC-SHA512, 15 000 iterations, 2048-bit RFC 3526 prime, g=2.
    /// srpUsername = uppercase hex of SHA256(UPPER(email)).
    /// Mirrors CypherCore BNetAccountManager + SRP6/BnetSRP6v2Hash256.
    /// </summary>
    public static class BNet
    {
        private const int G = 2;
        private static readonly BigInteger N = new(
            Convert.FromHexString(
                "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050" +
                "A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50" +
                "E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8" +
                "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773B" +
                "CA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F87748" +
                "544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6" +
                "AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB6" +
                "94B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73"),
            isUnsigned: true, isBigEndian: true);

        /// <summary>Returns HEX(SHA256(UPPER(email))) -- the SRP identity string.</summary>
        public static string GetSrpUsername(string email) =>
            Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(email.ToUpperInvariant())));

        /// <summary>Generates a random salt and computes the SRP6v2 verifier.</summary>
        public static (byte[] Salt, byte[] Verifier) MakeRegistrationData(
            string srpUsername, string password)
        {
            byte[] salt     = RandomNumberGenerator.GetBytes(32);
            byte[] verifier = CalculateVerifier(srpUsername, password, salt);
            return (salt, verifier);
        }

        /// <summary>The verifier for a salt that is already stored (to check a password against it).</summary>
        public static byte[] CalculateVerifier(
            string srpUsername, string password, byte[] salt)
        {
            BigInteger x = CalculateX(srpUsername, password, salt);
            return BigInteger.ModPow(G, x, N).ToByteArray(isUnsigned: true, isBigEndian: false);
        }

        private static BigInteger CalculateX(
            string srpUsername, string password, byte[] salt)
        {
            byte[] input  = Encoding.UTF8.GetBytes(srpUsername + ":" + password);
            byte[] xBytes = Rfc2898DeriveBytes.Pbkdf2(input, salt, 15_000, HashAlgorithmName.SHA512, 64);
            BigInteger x = new(xBytes, isUnsigned: true, isBigEndian: true);
            // Overflow fix from CypherCore: if MSB is set, subtract 2^512
            if ((xBytes[0] & 0x80) != 0)
                x -= new BigInteger([1, ..new byte[64]], isUnsigned: true);
            if (x.Sign == -1)
                x += N - 1;
            return x % (N - 1);
        }
    }

    /// <summary>
    /// GruntSRP6 -- TrinityCore 4.x / CypherCore in-game account SRP6.
    /// SHA1, big-endian x, 32-byte WoW prime, g=7.
    /// Used for game accounts linked to BNet accounts (username = "{bnetId}#1").
    /// Mirrors CypherCore SRP6.GruntSRP6.
    /// </summary>
    public static class GruntSRP6
    {
        private const int G = 7;
        private static readonly BigInteger N = new(
            Convert.FromHexString("894B645E89E1535BBDAD5B8B290650530801B18EBFBF5E8FAB3C82872A3E9BB7"),
            isUnsigned: true, isBigEndian: true);

        /// <summary>Generates a random salt and computes the SRP6 verifier (big-endian x).</summary>
        public static (byte[] Salt, byte[] Verifier) MakeRegistrationData(
            string username, string password)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(32);
            return (salt, CalculateVerifier(username, password, salt));
        }

        /// <summary>The verifier for a salt that is already stored (to check a password against it).</summary>
        public static byte[] CalculateVerifier(string username, string password, byte[] salt)
        {
            byte[] h = SHA1.HashData(Encoding.UTF8.GetBytes(
                $"{username.ToUpperInvariant()}:{password.ToUpperInvariant()}"));
            // CypherCore uses big-endian byte order for x -- distinct from LegacySha1
            BigInteger x = new(SHA1.HashData([..salt, ..h]),
                isUnsigned: true, isBigEndian: true);
            byte[] v = BigInteger.ModPow(G, x, N).ToByteArray(isUnsigned: true, isBigEndian: false);
            if (v.Length < 32) Array.Resize(ref v, 32);
            return v[..32];
        }
    }

    /// <summary>
    /// CMaNGOS SRP6: the game client's own scheme (the one <see cref="LegacySha1"/> computes), with the salt
    /// and the verifier kept as numbers in hex text (<c>account.s</c> / <c>account.v</c>, most significant
    /// digit first, as OpenSSL's BN_bn2hex writes them). The login server sends the salt's bytes least
    /// significant first, so those are the bytes that are hashed: x = SHA1(salt bytes || SHA1(USER:PASS)).
    /// Checked against cmangos' SRP6::CalculateVerifier and AccountMgr::CreateAccount.
    /// </summary>
    public static class CMaNGos
    {
        /// <summary>A new salt and the verifier for it, both as the hex text the account table keeps.</summary>
        public static (string SaltHex, string VerifierHex) MakeRegistrationData(string username, string password)
        {
            // The server hashes the salt without leading zeros but sends it as 32 bytes: a salt
            // whose top byte is 0 would never log in, so that byte is never 0 here
            byte[] wire = RandomNumberGenerator.GetBytes(32);
            if (wire[31] == 0) wire[31] = 1;
            return (Hex(wire), CalculateVerifierHex(username, password, Hex(wire)));
        }

        /// <summary>The verifier (hex) for the salt (hex) an account already has.</summary>
        public static string CalculateVerifierHex(string username, string password, string saltHex)
        {
            // Least significant byte first, without leading zeros: what the server hashes
            var salt = BigInteger.Parse("0" + saltHex.Trim(), NumberStyles.AllowHexSpecifier)
                .ToByteArray(isUnsigned: true, isBigEndian: false);
            return Hex(LegacySha1.CreateVerifier(username, password, salt));
        }

        /// <summary>Whether two hex numbers are the same number (the server writes them without leading zeros).</summary>
        public static bool SameNumber(string hexA, string hexB) =>
            BigInteger.TryParse("0" + hexA.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var a)
            && BigInteger.TryParse("0" + hexB.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)
            && a == b;

        // Bytes least significant first -> the number in hex, 64 digits
        private static string Hex(byte[] littleEndian) =>
            Convert.ToHexString([.. littleEndian.Reverse()]).PadLeft(64, '0');
    }
}

#pragma warning restore CA5350, CA5351
