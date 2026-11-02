using RorexAutoResume.Core.Json;

namespace RorexAutoResume.Tests;

public sealed class ChatGptProjectUrlTests
{
    [Theory]
    [InlineData(
        "https://chatgpt.com/g/g-project/project?tab=sources",
        "https://chatgpt.com/g/g-project/project")]
    [InlineData(
        "https://chatgpt.com/g/g-project/project?tab=sources#resume",
        "https://chatgpt.com/g/g-project/project")]
    [InlineData(
        "https://chatgpt.com/g/g-project/project",
        "https://chatgpt.com/g/g-project/project")]
    public void ForChat_RemovesTabAndFragment(string input, string expected)
    {
        Assert.Equal(expected, ChatGptProjectUrl.ForChat(input));
    }

    [Theory]
    [InlineData("https://example.com/g/project")]
    [InlineData("http://chatgpt.com/g/project")]
    [InlineData("not a URL")]
    public void ForChat_RejectsInvalidProjectUrl(string input)
    {
        Assert.Throws<ArgumentException>(() => ChatGptProjectUrl.ForChat(input));
    }
}
