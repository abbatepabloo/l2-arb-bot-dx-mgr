using System.Text;

namespace ArbitrumBot.Dex;

/// <summary>
/// Minimal Keccak-256 implementation used to compute Uniswap V4 pool IDs and
/// function selectors without pulling in an external dependency.
/// Uses Keccak (not SHA3-256): domain byte 0x01, not 0x06.
/// Assumes little-endian host (x86/x64 on Windows).
/// </summary>
internal static class Keccak256
{
    private const int Rate = 136; // (1600 - 2*256) / 8 bytes for Keccak-256

    private static readonly ulong[] RC = [
        0x0000000000000001UL, 0x0000000000008082UL, 0x800000000000808aUL, 0x8000000080008000UL,
        0x000000000000808bUL, 0x0000000080000001UL, 0x8000000080008081UL, 0x8000000000008009UL,
        0x000000000000008aUL, 0x0000000000000088UL, 0x0000000080008009UL, 0x000000008000000aUL,
        0x000000008000808bUL, 0x800000000000008bUL, 0x8000000000008089UL, 0x8000000000008003UL,
        0x8000000000008002UL, 0x8000000000000080UL, 0x000000000000800aUL, 0x800000008000000aUL,
        0x8000000080008081UL, 0x8000000000008080UL, 0x0000000080000001UL, 0x8000000080008008UL,
    ];

    // Rotation offsets: ROT[x, y] per the Keccak spec
    private static readonly int[,] ROT = {
        {  0, 36,  3, 41, 18 },
        {  1, 44, 10, 45,  2 },
        { 62,  6, 43, 15, 61 },
        { 28, 55, 25, 21, 56 },
        { 27, 20, 39,  8, 14 },
    };

    public static byte[] Hash(byte[] data)
    {
        var state = new ulong[5, 5];

        // Keccak padding: 0x01 byte, then zeros, last byte of rate block OR'd with 0x80
        int paddedLen = (data.Length / Rate + 1) * Rate;
        var padded    = new byte[paddedLen];
        Buffer.BlockCopy(data, 0, padded, 0, data.Length);
        padded[data.Length] =  0x01;
        padded[^1]          |= 0x80;

        // Absorb
        for (int block = 0; block < paddedLen; block += Rate)
        {
            for (int i = 0; i < Rate / 8; i++)
                state[i % 5, i / 5] ^= BitConverter.ToUInt64(padded, block + i * 8);
            KeccakF(state);
        }

        // Squeeze: first 32 bytes = 4 lanes in lane order (0,0),(1,0),(2,0),(3,0)
        var output = new byte[32];
        for (int i = 0; i < 4; i++)
            Buffer.BlockCopy(BitConverter.GetBytes(state[i % 5, i / 5]), 0, output, i * 8, 8);
        return output;
    }

    public static byte[] Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));

    /// <summary>Returns "0x" + 64-char lowercase hex of the hash.</summary>
    public static string HashHex(byte[] data) => "0x" + Convert.ToHexString(Hash(data)).ToLowerInvariant();
    public static string HashHex(string text)  => HashHex(Encoding.UTF8.GetBytes(text));

    /// <summary>Returns "0x" + 8-char function selector (first 4 bytes of hash).</summary>
    public static string Selector(string sig) =>
        "0x" + Convert.ToHexString(Hash(Encoding.UTF8.GetBytes(sig)), 0, 4).ToLowerInvariant();

    private static void KeccakF(ulong[,] A)
    {
        var C = new ulong[5];
        var D = new ulong[5];
        var B = new ulong[5, 5];

        for (int r = 0; r < 24; r++)
        {
            // θ
            for (int x = 0; x < 5; x++)
                C[x] = A[x, 0] ^ A[x, 1] ^ A[x, 2] ^ A[x, 3] ^ A[x, 4];
            for (int x = 0; x < 5; x++)
                D[x] = C[(x + 4) % 5] ^ RotL(C[(x + 1) % 5], 1);
            for (int x = 0; x < 5; x++)
                for (int y = 0; y < 5; y++)
                    A[x, y] ^= D[x];

            // ρ + π
            for (int x = 0; x < 5; x++)
                for (int y = 0; y < 5; y++)
                    B[y, (2 * x + 3 * y) % 5] = RotL(A[x, y], ROT[x, y]);

            // χ
            for (int x = 0; x < 5; x++)
                for (int y = 0; y < 5; y++)
                    A[x, y] = B[x, y] ^ (~B[(x + 1) % 5, y] & B[(x + 2) % 5, y]);

            // ι
            A[0, 0] ^= RC[r];
        }
    }

    private static ulong RotL(ulong x, int n) => n == 0 ? x : (x << n) | (x >> (64 - n));
}
