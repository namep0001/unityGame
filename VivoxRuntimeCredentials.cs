/// <summary>
/// Runtime Vivox connection settings.
///
/// Copy the Server, Domain, and Token Issuer values from:
/// Unity Dashboard > Vivox Voice and Text Chat > Credentials.
///
/// This project uses Unity Authentication for Vivox access-token generation,
/// so the Vivox signing key is not stored in the game client.
/// </summary>
public static class VivoxRuntimeCredentials
{
    // Example format only. Replace each value with the matching Dashboard value.
    public const string Server = "";
    public const string Domain = "";
    public const string Issuer = "";

    public static bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Server) &&
        !string.IsNullOrWhiteSpace(Domain) &&
        !string.IsNullOrWhiteSpace(Issuer);
}
