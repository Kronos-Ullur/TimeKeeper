using System.Security.Cryptography;
using System.Text;

namespace Kronos.Infrastructure.Persistence;

public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string stored);
}

/// <summary>Chiffrement DPAPI lié au compte Windows de l'utilisateur.</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "Kronos.Secrets.v1"u8.ToArray();

    public string Protect(string plain) =>
        string.IsNullOrEmpty(plain)
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return ""; // base copiée depuis un autre compte : le jeton doit être ressaisi
        }
    }
}

/// <summary>Pour les tests uniquement.</summary>
public sealed class PlainTextSecretProtector : ISecretProtector
{
    public string Protect(string plain) => plain;
    public string Unprotect(string stored) => stored;
}
