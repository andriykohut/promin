using Promin.Protocol.Messages;

namespace Promin.Protocol.Tests.Messages;

public class WebAddressTests
{
    [Theory]
    [InlineData("forms.gle/abc", "https://forms.gle/abc")]
    [InlineData("  https://example.com/a?b=1  ", "https://example.com/a?b=1")]
    [InlineData("http://example.com", "http://example.com/")]
    [InlineData("HTTPS://Example.com/Quiz", "https://example.com/Quiz")]
    [InlineData("localhost:8080/task", "https://localhost:8080/task")]
    [InlineData("example.com/go?next=https://other.example/", "https://example.com/go?next=https://other.example/")]
    public void FromTyped_GivesTheAddressAPcOpens(string typed, string expected) =>
        Assert.Equal(expected, WebAddress.FromTyped(typed));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("ms-settings:display")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.com/file")]
    [InlineData(@"C:\Windows\notepad.exe")]
    [InlineData(@"\\server\share\quiz.html")]
    [InlineData("https://")]
    [InlineData("exa mple.com")]
    public void FromTyped_RefusesWhatIsNotAWebPage(string typed) =>
        Assert.Null(WebAddress.FromTyped(typed));

    [Fact]
    public void FromTyped_RefusesAnAddressOverTheLimit() =>
        Assert.Null(WebAddress.FromTyped("https://example.com/" + new string('a', WebAddress.MaxLength)));

    [Theory]
    [InlineData("forms.gle/abc")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("ms-settings:display")]
    [InlineData("")]
    public void Check_AddsNoSchemeAndRefusesTheRest(string address) =>
        Assert.Null(WebAddress.Check(address));

    [Fact]
    public void Check_EscapesQuotesAndSpaces()
    {
        var address = WebAddress.Check("https://example.com/a b\"c");

        Assert.Equal("https://example.com/a%20b%22c", address);
    }
}
