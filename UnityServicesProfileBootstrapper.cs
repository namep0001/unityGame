using System;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Core;
using UnityEngine;

/// <summary>
/// Initializes Unity Services with an isolated Authentication profile.
/// This allows several local game processes to represent different players
/// during multiplayer testing instead of sharing the default PlayerPrefs profile.
/// </summary>
public static class UnityServicesProfileBootstrapper
{
    private static Task initializationTask;
    private static string activeProfileName;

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
            return Task.CompletedTask;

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
            return;

        InitializationOptions options = new InitializationOptions();
        options.SetProfile(ActiveProfileName);

        Debug.Log("[Unity Services] Initializing with Authentication profile: " +
                  ActiveProfileName);

        await UnityServices.InitializeAsync(options);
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
