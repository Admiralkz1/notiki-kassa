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

    [DllImport(Lib, CallingConvention = C)] static extern int crypto_box_keypair([Out] byte[] pk, [Out] byte[] sk);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_sign_keypair([Out] byte[] pk, [Out] byte[] sk);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_box_seal([Out] byte[] box, byte[] msg, ulong size, byte[] pk);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_sign_detached(
        [Out] byte[] sig, out ulong size, byte[] msg, ulong length, byte[] sk);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_secretstream_xchacha20poly1305_init_push(
        [Out] byte[] state, [Out] byte[] header, byte[] key);
    [DllImport(Lib, CallingConvention = C)] static extern int crypto_secretstream_xchacha20poly1305_push(
        [In, Out] byte[] state, [Out] byte[] cipher, out ulong size, byte[] plain, ulong length,
        byte[] aad, ulong aadSize, byte tag);

    static void Generate(string path)
    {
        var pk = new byte[32];
        var sk = new byte[32];
        var verify = new byte[32];
        var signing = new byte[64];
        Check(crypto_box_keypair(pk, sk) == 0 && crypto_sign_keypair(verify, signing) == 0);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var box = new byte[80];
        Check(crypto_box_seal(box, key, 32, pk) == 0);
        var state = new byte[crypto_secretstream_xchacha20poly1305_statebytes().ToUInt32()];
        var header = new byte[24];
        Check(crypto_secretstream_xchacha20poly1305_init_push(state, header, key) == 0);
        var aad = System.Text.Encoding.ASCII.GetBytes("NB01").Concat(box).Concat(header).ToArray();
        var plain = System.Text.Encoding.UTF8.GetBytes("Notiki / проверка");
        using var output = new MemoryStream();
        output.Write(aad);
        foreach (var block in new[] { plain, Array.Empty<byte>() })
        {
            var cipher = new byte[block.Length + 17];
            Check(crypto_secretstream_xchacha20poly1305_push(state, cipher, out var len, block,
                (ulong)block.Length, aad, (ulong)aad.Length, (byte)(block.Length == 0 ? 3 : 0)) == 0);
            Check(len == (ulong)cipher.Length);
            output.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(cipher.Length)));
            output.Write(cipher);
        }
        var message = output.ToArray();
        var signature = new byte[64];
        Check(crypto_sign_detached(signature, out var size, message, (ulong)message.Length, signing) == 0 && size == 64);
        File.WriteAllLines(path, new[] { pk, sk, verify, message, signature, plain }
            .Select(value => Convert.ToHexString(value).ToLowerInvariant()));
    }

    static void Main(string[] args)
    {
        Check(sodium_init() >= 0);
        var path = args.Length == 0 ? "vector.txt" : args.Last();
        if (args.Length == 2 && args[0] == "--generate") Generate(path);
        var fields = File.ReadAllLines(path).Select(Hex).ToArray();
        var msg = fields[3];
        Check(fields.Length == 6 && fields[0].Length == 32 && fields[1].Length == 32 &&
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
