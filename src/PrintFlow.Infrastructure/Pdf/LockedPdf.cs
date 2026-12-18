using System.Security.Cryptography;
using System.Text.Json;
namespace PrintFlow.Infrastructure.Pdf;

public sealed record LockedPdf(byte[] Ciphertext, byte[] Salt, byte[] Iv, int Iterations)
{
    public static LockedPdf Read(ReadOnlySpan<byte> data)
    {
        var value = JsonSerializer.Deserialize<LockedPdf>(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (value is not { Salt.Length: >= 16 and <= 64, Iv.Length: 12, Ciphertext.Length: > 16,
            Iterations: >= 100000 and <= 2000000 })
            throw new InvalidDataException("Invalid encrypted PDF envelope or PBKDF2 iteration count.");
        return value;
    }

    public byte[] Unlock(ReadOnlySpan<char> password)
    {
        Span<byte> key = stackalloc byte[32];
        var clear = new byte[Ciphertext.Length - 16];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, Salt, key, Iterations, HashAlgorithmName.SHA256);
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(Iv, Ciphertext.AsSpan(0, clear.Length), Ciphertext.AsSpan(clear.Length), clear);
            if (!clear.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidDataException("Unlocked file is missing the %PDF- header.");
            return clear;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(clear);
            throw new InvalidDataException("Wrong password — file could not be unlocked");
        }
        catch { CryptographicOperations.ZeroMemory(clear); throw; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
