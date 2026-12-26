using System;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Vivox;
using UnityEngine;

/// <summary>
/// Initializes Unity Services with an isolated Authentication profile and
/// supplies the manually configured Vivox credentials before any service
/// (including Relay) can initialize Unity Services.
/// </summary>
public static class UnityServicesProfileBootstrapper
{
    private static Task initializationTask;
    private static string activeProfileName;
    private static bool vivoxCredentialsIncludedAtInitialization;

    public static string ActiveProfileName
    {
        get
        {
            if (string.IsNullOrEmpty(activeProfileName))
                activeProfileName = CreateProfileName();

            return activeProfileName;
        }
    }

    public static Task InitializeAsync()
    {
        if (UnityServices.State == ServicesInitializationState.Initialized)
        {
            // InitializationOptions cannot be changed after Unity Services starts.
            // Fail explicitly instead of silently running Vivox without the
            // manually supplied credentials.
            if (VivoxRuntimeCredentials.IsConfigured &&
                !vivoxCredentialsIncludedAtInitialization)
            {
                throw new InvalidOperationException(
                    "Unity Services was initialized before the manual Vivox credentials " +
                    "were applied. Make sure this bootstrapper is the first code that " +
                    "initializes Unity Services."
                );
            }

            return Task.CompletedTask;
        }

        if (initializationTask == null ||
            initializationTask.IsFaulted ||
            initializationTask.IsCanceled)
        {
            initializationTask = InitializeInternalAsync();
        }

        return initializationTask;
    }

    private static async Task InitializeInternalAsync()
    {
        if (UnityServices.State == ServicesInitializationState.Initialized)
        {
            if (VivoxRuntimeCredentials.IsConfigured &&
                !vivoxCredentialsIncludedAtInitialization)
            {
                throw new InvalidOperationException(
                    "Unity Services was initialized before the manual Vivox credentials " +
                    "were applied. Make sure this bootstrapper is the first code that " +
                    "initializes Unity Services."
                );
            }

            return;
        }

        InitializationOptions options = new InitializationOptions();
        options.SetProfile(ActiveProfileName);

        bool includeVivoxCredentials = VivoxRuntimeCredentials.IsConfigured;

        if (includeVivoxCredentials)
        {
            // Pass the credentials at the same time as the profile. This must
            // happen before the first UnityServices.InitializeAsync call.
            options.SetVivoxCredentials(
                VivoxRuntimeCredentials.Server,
                VivoxRuntimeCredentials.Domain,
                VivoxRuntimeCredentials.Issuer
            );

            Debug.Log("[Unity Services] Manual Vivox credentials added to runtime initialization.");
        }
        else
        {
            Debug.LogWarning(
                "[Unity Services] Vivox credentials are not configured. " +
                "Relay can still initialize, but Vivox voice will remain unavailable."
            );
        }

        Debug.Log("[Unity Services] Initializing with Authentication profile: " +
                  ActiveProfileName);

        try
        {
            await UnityServices.InitializeAsync(options);
            vivoxCredentialsIncludedAtInitialization = includeVivoxCredentials;
        }
        catch
        {
            vivoxCredentialsIncludedAtInitialization = false;
            throw;
        }
    }

    private static string CreateProfileName()
    {
        string[] arguments = Environment.GetCommandLineArgs();

        for (int i = 0; i < arguments.Length; i++)
        {
            if (!string.Equals(arguments[i], "-authProfile",
                    StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 1 < arguments.Length)
            {
                string suppliedProfile = SanitizeProfileName(arguments[i + 1]);
                if (!string.IsNullOrEmpty(suppliedProfile))
                    return suppliedProfile;
            }
        }

#if UNITY_EDITOR
        // Keep the Editor identity stable while each standalone process gets
        // a separate temporary identity for local multiplayer testing.
        return "editor";
#else
        return "local_" + Guid.NewGuid().ToString("N").Substring(0, 20);
#endif
    }

    private static string SanitizeProfileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        char[] result = new char[Math.Min(value.Length, 30)];
        int length = 0;

        foreach (char character in value)
        {
            if (char.IsLetterOrDigit(character) ||
                character == '-' ||
                character == '_')
            {
                result[length++] = character;

                if (length == result.Length)
                    break;
            }
        }

        return length == 0 ? null : new string(result, 0, length);
    }
}
