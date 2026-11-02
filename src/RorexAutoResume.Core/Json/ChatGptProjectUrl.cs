namespace RorexAutoResume.Core.Json;

public static class ChatGptProjectUrl
{
    public static string ForChat(string projectUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectUrl);

        if (!Uri.TryCreate(projectUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "A valid HTTPS ChatGPT project URL is required.",
                nameof(projectUrl));
        }

        // A project URL copied while the Sources tab is open includes
        // ?tab=sources. Navigating a worker there makes the source editor look
        // like a message composer. Always open the project's chat surface.
        return new UriBuilder(uri)
        {
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri.AbsoluteUri;
    }
}
