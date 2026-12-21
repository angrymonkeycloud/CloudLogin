using System.Security.Cryptography;

namespace AngryMonkey.CloudLogin;

/// <summary>
/// The short code a QR sign-in shows on both screens: beside the QR, and on the phone that approves it. Both work it out from the
/// request id, so the person approves only when the two match. It is a check for the person's eyes, not a secret: anyone holding the
/// link can work it out.
/// </summary>
public static class LoginRequestCodes
{
    /// <summary>No vowels (no words) and no 0/O/1/I lookalikes, as for device user codes.</summary>
    private const string Alphabet = "BCDFGHJKLMNPQRSTVWXZ23456789";

    public static string For(Guid requestId)
    {
        byte[] hash = SHA256.HashData(requestId.ToByteArray());
        char[] code = new char[8];

        for (int index = 0; index < code.Length; index++)
            code[index] = Alphabet[hash[index] % Alphabet.Length];

        return $"{new string(code, 0, 4)}-{new string(code, 4, 4)}";
    }
}
