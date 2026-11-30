namespace TrainerApp.Services;

public class AzureOpenAISettings
{
    public const string AstraDeployment = "gpt-6.2-astra";
    private const string VerifiedResource = "ta-ai-api52kum";
    internal static readonly Uri ChatEndpoint = new($"https://{VerifiedResource}.cognitiveservices.azure.com/openai/v1/chat/completions");

    public string Endpoint { get; set; } = string.Empty;
    // Deliberately separate from the historical DeploymentName (often a router/Key Vault reference).
    public string PlanningDeploymentName { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;

    internal bool IsConfigured => PlanningDeploymentName == AstraDeployment &&
        !string.IsNullOrWhiteSpace(ApiKey) && !ApiKey.StartsWith("@Microsoft.KeyVault(", StringComparison.OrdinalIgnoreCase) &&
        Uri.TryCreate(Endpoint, UriKind.Absolute, out var u) && u.Scheme == "https" && u.IsDefaultPort &&
        u.AbsolutePath == "/" && u.UserInfo == "" && u.Query == "" && u.Fragment == "" &&
        (u.Host == ChatEndpoint.Host || u.Host == $"{VerifiedResource}.openai.azure.com" ||
            u.Host == $"{VerifiedResource}.services.ai.azure.com");
}
