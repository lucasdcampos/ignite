namespace Ignite.Psn;

/// <summary>
/// OAuth client used for PSN sign-in (docs/protocol/02-psn-account.md). Defaults to the
/// official Remote Play app's public client; environment variables override it.
/// </summary>
public sealed record PsnOAuthOptions(string ClientId, string ClientSecret)
{
    public const string AuthorizeEndpoint = "https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/authorize";
    public const string TokenEndpoint = "https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/token";
    public const string RedirectUri = "https://remoteplay.dl.playstation.net/remoteplay/redirect";
    public const string Scope =
        "psn:clientapp referenceDataService:countryConfig.read pushNotification:webSocket.desktop.connect sessionManager:remotePlaySession.system.update";

    public const string ClientIdVariable = "IGNITE_PSN_CLIENT_ID";
    public const string ClientSecretVariable = "IGNITE_PSN_CLIENT_SECRET";

    /// <summary>Public OAuth client of the official Remote Play app.</summary>
    public static readonly PsnOAuthOptions RemotePlayApp = new("ba495a24-818c-472b-b12d-ff231c1b5745", "mvaiZkRsAsI1IBkY");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    /// <summary>The client named by the environment variables, or the Remote Play app's.</summary>
    public static PsnOAuthOptions Resolve()
    {
        var fromEnvironment = new PsnOAuthOptions(
            Environment.GetEnvironmentVariable(ClientIdVariable) ?? "",
            Environment.GetEnvironmentVariable(ClientSecretVariable) ?? "");
        return fromEnvironment.IsConfigured ? fromEnvironment : RemotePlayApp;
    }
}
