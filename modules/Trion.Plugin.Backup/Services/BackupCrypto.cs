using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Trion.Plugin.Backup.Services;

/// <summary>
/// Encrypts a backup file with a passphrase before it leaves this machine. The key is PBKDF2-SHA256 of the
/// passphrase (600,000 rounds, a random salt per file); the file is AES-256-GCM in pieces of 1 MiB, each with its
/// own nonce (a random start plus its number) and bound to its number and to whether it is the last, so a file
/// that was cut short, extended, reordered or changed anywhere is refused instead of read.
/// File: "TRBK1" + 3 zero bytes, salt (16), rounds (int32), nonce start (4), then per piece: length (int32, the
/// highest bit set on the last), the encrypted bytes, the tag (16).
/// </summary>
public static class BackupCrypto
{
    private static readonly byte[] Magic = "TRBK1\0\0\0"u8.ToArray();
    private const int Rounds = 600_000, Piece = 1024 * 1024, Tag = 16;

    public static async Task EncryptAsync(string fromFile, string toFile, string passphrase, CancellationToken ct)
    {
        var salt  = RandomNumberGenerator.GetBytes(16);
        var start = RandomNumberGenerator.GetBytes(4);
        using var aes = new AesGcm(Key(passphrase, salt, Rounds), Tag);

        await using var input  = File.OpenRead(fromFile);
        await using var output = File.Create(toFile);
        var head = new byte[4];
        await output.WriteAsync(Magic, ct);
        await output.WriteAsync(salt, ct);
        BinaryPrimitives.WriteInt32LittleEndian(head, Rounds);
        await output.WriteAsync(head, ct);
        await output.WriteAsync(start, ct);

        byte[] plain = new byte[Piece], next = new byte[Piece], sealedBytes = new byte[Piece], tag = new byte[Tag];
        var have = await input.ReadAtLeastAsync(plain, Piece, throwOnEndOfStream: false, ct);
        for (ulong number = 0; ; number++)
        {
            ct.ThrowIfCancellationRequested();
            // One piece ahead, to know which is the last
            var ahead = have == Piece ? await input.ReadAtLeastAsync(next, Piece, throwOnEndOfStream: false, ct) : 0;
            var last  = ahead == 0;
            aes.Encrypt(Nonce(start, number), plain.AsSpan(0, have), sealedBytes.AsSpan(0, have), tag, Bound(number, last));
            BinaryPrimitives.WriteUInt32LittleEndian(head, (uint)have | (last ? 0x8000_0000u : 0));
            await output.WriteAsync(head, ct);
            await output.WriteAsync(sealedBytes.AsMemory(0, have), ct);
            await output.WriteAsync(tag, ct);
            if (last) break;
            (plain, next) = (next, plain);
            have = ahead;
        }
    }

    /// <summary>Throws <see cref="BackupException"/> for a wrong passphrase and for a file that is damaged or cut short.</summary>
    public static async Task DecryptAsync(string fromFile, string toFile, string passphrase, CancellationToken ct)
    {
        await using var input = File.OpenRead(fromFile);
        var header = new byte[Magic.Length + 16 + 4 + 4];
        if (await input.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct) != header.Length
            || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new BackupException("This is not an encrypted Trion backup, or its beginning is damaged.");
        var salt   = header.AsSpan(Magic.Length, 16).ToArray();
        var rounds = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(Magic.Length + 16, 4));
        var start  = header.AsSpan(Magic.Length + 20, 4).ToArray();
        if (rounds is < 100_000 or > 10_000_000)
            throw new BackupException("This is not an encrypted Trion backup, or its beginning is damaged.");
        using var aes = new AesGcm(Key(passphrase, salt, rounds), Tag);

        await using var output = File.Create(toFile);
        byte[] head = new byte[4], sealedBytes = new byte[Piece], plain = new byte[Piece], tag = new byte[Tag];
        for (ulong number = 0; ; number++)
        {
            ct.ThrowIfCancellationRequested();
            if (await input.ReadAtLeastAsync(head, 4, throwOnEndOfStream: false, ct) != 4)
                throw new BackupException("The backup file ends too early: it was cut short.");
            var word = BinaryPrimitives.ReadUInt32LittleEndian(head);
            var last = (word & 0x8000_0000u) != 0;
            var size = (int)(word & 0x7FFF_FFFF);
            if (size > Piece) throw new BackupException("The backup file is damaged.");
            if (await input.ReadAtLeastAsync(sealedBytes.AsMemory(0, size), size, throwOnEndOfStream: false, ct) != size
                || await input.ReadAtLeastAsync(tag, Tag, throwOnEndOfStream: false, ct) != Tag)
                throw new BackupException("The backup file ends too early: it was cut short.");
            try
            {
                aes.Decrypt(Nonce(start, number), sealedBytes.AsSpan(0, size), tag, plain.AsSpan(0, size), Bound(number, last));
            }
            catch (CryptographicException)
            {
                throw number == 0
                    ? new BackupException("The passphrase is wrong, or the backup file is damaged.")
                    : new BackupException("The backup file is damaged.");
            }
            await output.WriteAsync(plain.AsMemory(0, size), ct);
            if (!last) continue;
            if (input.Position != input.Length) throw new BackupException("The backup file is damaged.");
            return;
        }
    }

    private static byte[] Key(string passphrase, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, rounds, HashAlgorithmName.SHA256, 32);

    private static byte[] Nonce(byte[] start, ulong number)
    {
        var nonce = new byte[12];
        start.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), number);
        return nonce;
    }

    private static byte[] Bound(ulong number, bool last)
    {
        var bound = new byte[9];
        BinaryPrimitives.WriteUInt64LittleEndian(bound, number);
        bound[8] = last ? (byte)1 : (byte)0;
        return bound;
    }
}
