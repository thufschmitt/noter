using Windows.Security.Credentials;

namespace Longhand.Services;

/// <summary>Keeps the Mistral API key in Windows Credential Manager (PasswordVault), never in files or code.</summary>
public static class MistralKeyStore
{
    const string Resource = "Longhand", User = "mistral-api-key";
    static readonly object Gate = new();

    public static string? Load()
    {
        lock (Gate)
        {
            try
            {
                var credential = new PasswordVault().Retrieve(Resource, User);
                credential.RetrievePassword();
                return MistralService.CleanKey(credential.Password);
            }
            catch
            {
                return null; // Retrieve throws when there is none.
            }
        }
    }

    public static void Save(string key)
    {
        lock (Gate)
        {
            ClearLocked();
            new PasswordVault().Add(new PasswordCredential(Resource, User, key));
        }
    }

    public static void Clear()
    {
        lock (Gate) ClearLocked();
    }

    static void ClearLocked()
    {
        var vault = new PasswordVault();
        try { vault.Remove(vault.Retrieve(Resource, User)); }
        catch { } // there was none
    }
}
