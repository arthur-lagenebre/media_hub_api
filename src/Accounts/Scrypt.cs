using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MediaHub.Accounts;

/// <summary>scrypt (RFC 7914), absent de la bibliothèque standard : les mots de passe déjà enregistrés en dépendent.</summary>
public static class Scrypt
{
    public static byte[] DeriveKey(byte[] password, byte[] salt, int n, int r, int p, int length)
    {
        if (n < 2 || !BitOperations.IsPow2(n) || r < 1 || p < 1 || 128L * n * r > 64L << 20 || 128L * p * r > 1L << 20)
            throw new ArgumentException("paramètres scrypt refusés");

        int blockSize = 128 * r;
        byte[] blocks = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1, HashAlgorithmName.SHA256, p * blockSize);

        for (int i = 0; i < p; i++)
            Mix(blocks.AsSpan(i * blockSize, blockSize), n, r);

        return Rfc2898DeriveBytes.Pbkdf2(password, blocks, 1, HashAlgorithmName.SHA256, length);
    }

    private static void Mix(Span<byte> block, int n, int r)
    {
        int words = 32 * r;
        uint[] x = new uint[words];
        uint[] y = new uint[words];
        uint[] table = new uint[n * words];

        for (int i = 0; i < words; i++)
            x[i] = BinaryPrimitives.ReadUInt32LittleEndian(block[(i * 4)..]);

        for (int i = 0; i < n; i++)
        {
            x.CopyTo(table, i * words);
            BlockMix(x, y, r);
            (x, y) = (y, x);
        }

        for (int i = 0; i < n; i++)
        {
            int j = (int)(x[words - 16] & (uint)(n - 1));
            Xor(x, table.AsSpan(j * words, words));
            BlockMix(x, y, r);
            (x, y) = (y, x);
        }

        for (int i = 0; i < words; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(block[(i * 4)..], x[i]);
    }

    private static void BlockMix(ReadOnlySpan<uint> input, Span<uint> output, int r)
    {
        Span<uint> state = stackalloc uint[16];
        input[^16..].CopyTo(state);

        for (int i = 0; i < 2 * r; i++)
        {
            Xor(state, input.Slice(i * 16, 16));
            Salsa(state);
            state.CopyTo(output[((i / 2 + (i % 2 == 0 ? 0 : r)) * 16)..]);
        }
    }

    private static void Xor(Span<uint> target, ReadOnlySpan<uint> source)
    {
        Span<Vector<uint>> left = MemoryMarshal.Cast<uint, Vector<uint>>(target);
        ReadOnlySpan<Vector<uint>> right = MemoryMarshal.Cast<uint, Vector<uint>>(source);

        for (int i = 0; i < left.Length; i++)
            left[i] ^= right[i];

        for (int i = left.Length * Vector<uint>.Count; i < target.Length; i++)
            target[i] ^= source[i];
    }

    private static void Salsa(Span<uint> b)
    {
        Span<uint> x = stackalloc uint[16];
        b.CopyTo(x);

        for (int i = 0; i < 4; i++)
        {
            Quarter(ref x[0], ref x[4], ref x[8], ref x[12]);
            Quarter(ref x[5], ref x[9], ref x[13], ref x[1]);
            Quarter(ref x[10], ref x[14], ref x[2], ref x[6]);
            Quarter(ref x[15], ref x[3], ref x[7], ref x[11]);
            Quarter(ref x[0], ref x[1], ref x[2], ref x[3]);
            Quarter(ref x[5], ref x[6], ref x[7], ref x[4]);
            Quarter(ref x[10], ref x[11], ref x[8], ref x[9]);
            Quarter(ref x[15], ref x[12], ref x[13], ref x[14]);
        }

        for (int i = 0; i < 16; i++)
            b[i] += x[i];
    }

    private static void Quarter(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        b ^= BitOperations.RotateLeft(a + d, 7);
        c ^= BitOperations.RotateLeft(b + a, 9);
        d ^= BitOperations.RotateLeft(c + b, 13);
        a ^= BitOperations.RotateLeft(d + c, 18);
    }
}
