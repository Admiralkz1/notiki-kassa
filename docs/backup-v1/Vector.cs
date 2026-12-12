using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

// Standalone fixture reader only. No production code or user input.
class Vector
{
    const string Lib = "libsodium";
    const CallingConvention C = CallingConvention.Cdecl;

    [DllImport(Lib, CallingConvention = C)] static extern int sodium_init();
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_sign_verify_detached(
        byte[] sig, byte[] msg, ulong length, byte[] pk);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_box_seal_open(
        [Out] byte[] key, byte[] box, ulong length, byte[] pk, byte[] sk);
    [DllImport(Lib, CallingConvention = C)] static extern UIntPtr crypto_secretstream_xchacha20poly1305_statebytes();
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_secretstream_xchacha20poly1305_init_pull(
        [In, Out] byte[] state, byte[] header, byte[] key);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_secretstream_xchacha20poly1305_pull(
        [In, Out] byte[] state, [Out] byte[] plain, out ulong length, out byte tag,
        byte[] cipher, ulong size, byte[] aad, ulong aadSize);

    static byte[] Hex(string s)
    {
        return Enumerable.Range(0, s.Length / 2).Select(i => Convert.ToByte(s.Substring(i * 2, 2), 16)).ToArray();
    }

    static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException("Backup v1 fixture mismatch");
    }

    static void Main()
    {
        var fields = File.ReadAllLines("vector.txt").Select(Hex).ToArray();
        var msg = fields[3];
        Check(sodium_init() >= 0 && fields[0].Length == 32 && fields[1].Length == 32 &&
            fields[2].Length == 32 && fields[4].Length == 64 && msg.Length >= 108);
        Check(crypto_sign_verify_detached(fields[4], msg, (ulong)msg.Length, fields[2]) == 0);
        Check(crypto_sign_verify_detached(fields[4], msg, (ulong)msg.Length - 1, fields[2]) != 0);
        var aad = msg.Take(108).ToArray();
        Check(System.Text.Encoding.ASCII.GetString(aad, 0, 4) == "NB01");
        var box = aad.Skip(4).Take(80).ToArray();
        var key = new byte[32];
        Check(crypto_box_seal_open(key, box, 80, fields[0], new byte[32]) != 0);
        Check(crypto_box_seal_open(key, box, 80, fields[0], fields[1]) == 0);
        var state = new byte[crypto_secretstream_xchacha20poly1305_statebytes().ToUInt32()];
        Check(crypto_secretstream_xchacha20poly1305_init_pull(state, aad.Skip(84).ToArray(), key) == 0);
        int pos = 108;
        foreach (var expected in new[] {fields[5], new byte[0]})
        {
            int n = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(msg, pos));
            pos += 4;
            Check(n == expected.Length + 17 && n <= msg.Length - pos);
            var chunk = msg.Skip(pos).Take(n).ToArray();
            pos += n;
            var plain = new byte[n];
            ulong length;
            byte tag;
            Check(crypto_secretstream_xchacha20poly1305_pull((byte[])state.Clone(), plain, out length, out tag,
                chunk, (ulong)n, aad, 107) != 0);
            Check(crypto_secretstream_xchacha20poly1305_pull(state, plain, out length, out tag,
                chunk, (ulong)n, aad, 108) == 0);
            Check(length == (ulong)expected.Length && expected.SequenceEqual(plain.Take(expected.Length))
                && tag == (expected.Length == 0 ? 3 : 0));
        }
        Check(pos == msg.Length);
        Console.WriteLine("OK NB01");
    }
}
