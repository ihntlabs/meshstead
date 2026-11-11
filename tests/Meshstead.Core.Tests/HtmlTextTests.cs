using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class HtmlTextTests
{
    [Theory]
    [InlineData("<html><script>x()</script><p>Hello <b>there</b></p></html>", "Hello there")]
    [InlineData("<style>p { color: red }</style><p>a</p><p>b</p>", "a\nb")]
    [InlineData("<SCRIPT type=\"text/javascript\">var s = '<p>no</p>';</SCRIPT>yes", "yes")]
    [InlineData("<!-- <p>hidden</p> -->shown", "shown")]
    [InlineData("before<script>never closed <p>gone</p>", "before")]
    [InlineData("Tom &amp; Jerry &lt;b&gt; &quot;hi&quot; &#39;x&#39; caf&eacute;", "Tom & Jerry <b> \"hi\" 'x' café")]
    [InlineData("  lots \t of\r\n\r\n\n   space&nbsp;&nbsp;here  ", "lots of\nspace here")]
    [InlineData("1 < 2 and 3 > 2", "1 < 2 and 3 > 2")]
    [InlineData("<!doctype html><title>Page</title><div>Body</div>", "Page\nBody")]
    public void html_becomes_its_text(string html, string text) => HtmlText.From(html).ShouldBe(text);
}
