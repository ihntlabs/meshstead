using System.Text;
using Meshstead.Apps;
using Meshstead.Tools.Apps;
using Shouldly;

namespace Meshstead.Core.Tests.Apps;

public class AppWorkspaceInlinerTests
{
    // Minimal valid 1x1 PNG bytes (magic bytes + IHDR/IDAT/IEND).
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static Func<string, CancellationToken, Task<AppWorkspaceReadResult>> Files(
        Dictionary<string, byte[]> map) =>
        (path, _) => Task.FromResult(
            map.TryGetValue(path, out var bytes)
                ? AppWorkspaceReadResult.Found(bytes)
                : AppWorkspaceReadResult.NotFound());

    [Fact]
    public async Task inlines_css_module_js_and_png_with_attribute_order_and_relative_parent()
    {
        var html = """
            <!doctype html>
            <html>
            <head>
              <link href="./styles.css?v=1" rel="stylesheet">
              <link rel="preload stylesheet" media="screen" href="../shared/theme.css">
              <link rel="icon" href="./favicon.ico">
              <script type="module" src="./app.js" defer></script>
            </head>
            <body>
              <img alt="Logo" src="../assets/logo.png" class="h-6">
              <img src="data:image/png;base64,AAAA" alt="existing">
              <img src="blob:https://local/123" alt="blob">
              <script>const example = '<img src="https://cdn.example/not-scanned.png">';</script>
              <!-- <script src="https://cdn.example/commented.js"></script> -->
            </body>
            </html>
            """;

        var files = new Dictionary<string, byte[]>
        {
            ["garden-app/dist/styles.css"] = Encoding.UTF8.GetBytes("body { color: var(--color-text-primary); } /* </STYLE> */"),
            ["garden-app/shared/theme.css"] = Encoding.UTF8.GetBytes(":root { --x: 1; }"),
            ["garden-app/dist/app.js"] = Encoding.UTF8.GetBytes(
                "export const re = '$& $1 $_ $$'; export const tag = '</script></SCRIPT>'; export const html = '<img src=\"https://not-a-tag.example/x.png\">';"),
            ["garden-app/assets/logo.png"] = TinyPng,
        };

        var result = await AppWorkspaceInliner.InlineAsync(
            html,
            "garden-app/dist/index.html",
            Files(files));

        result.IsValid.ShouldBeTrue(result.Error);
        result.InlinedAssetCount.ShouldBe(4);
        var outHtml = result.Html!;

        // CSS inlined regardless of attribute order and </STYLE> escaped.
        outHtml.ShouldContain("<style>body { color: var(--color-text-primary); } /* <\\/style> */</style>");
        outHtml.ShouldContain("<style>:root { --x: 1; }</style>");
        outHtml.ShouldNotContain("href=\"./styles.css?v=1\"");
        outHtml.ShouldContain("<link rel=\"icon\" href=\"./favicon.ico\">");

        // Module script inlined with src stripped, type="module" & defer preserved, $&/$1/$_/$$ verbatim, </script> escaped.
        outHtml.ShouldContain("<script type=\"module\" defer>");
        outHtml.ShouldNotContain("src=\"./app.js\"");
        outHtml.ShouldContain("'$& $1 $_ $$'");
        outHtml.ShouldContain("'<\\/script><\\/script>'");
        outHtml.ShouldContain("https://not-a-tag.example/x.png");

        // PNG inlined as data URI with other attributes preserved.
        outHtml.ShouldContain($"src=\"data:image/png;base64,{Convert.ToBase64String(TinyPng)}\"");
        outHtml.ShouldContain("alt=\"Logo\"");
        outHtml.ShouldContain("class=\"h-6\"");

        // Existing data:/blob: left untouched.
        outHtml.ShouldContain("src=\"data:image/png;base64,AAAA\"");
        outHtml.ShouldContain("src=\"blob:https://local/123\"");
    }

    [Theory]
    [InlineData("<link rel=\"stylesheet\" href=\"https://cdn.example/a.css\">")]
    [InlineData("<link rel=\"stylesheet\" href=\"http://cdn.example/a.css\">")]
    [InlineData("<link rel=\"stylesheet\" href=\"//cdn.example/a.css\">")]
    [InlineData("<script src=\"https://cdn.example/a.js\"></script>")]
    [InlineData("<script src=\"http://cdn.example/a.js\"></script>")]
    [InlineData("<script src=\"//cdn.example/a.js\"></script>")]
    [InlineData("<img src=\"https://cdn.example/a.png\">")]
    [InlineData("<img src=\"http://cdn.example/a.png\">")]
    [InlineData("<img src=\"//cdn.example/a.png\">")]
    public async Task refuses_external_urls(string tag)
    {
        var html = $"<!doctype html><html><body>{tag}</body></html>";
        var result = await AppWorkspaceInliner.InlineAsync(html, "app/index.html", Files([]));

        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("connect-src 'none'");
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..%2f..%2fsecret.js")]
    [InlineData("/absolute/path.js")]
    public async Task refuses_workspace_escapes_and_absolute_paths(string badSrc)
    {
        var html = $"<!doctype html><html><body><script src=\"{badSrc}\"></script></body></html>";
        var result = await AppWorkspaceInliner.InlineAsync(html, "app/index.html", Files([]));

        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task refuses_svg_images_via_magic_byte_validation()
    {
        var html = "<!doctype html><html><body><img src=\"./icon.svg\"></body></html>";
        var files = new Dictionary<string, byte[]>
        {
            ["app/icon.svg"] = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"),
        };

        var result = await AppWorkspaceInliner.InlineAsync(html, "app/index.html", Files(files));
        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("raster image");
    }

    [Fact]
    public async Task refuses_more_than_max_assets()
    {
        var files = new Dictionary<string, byte[]>();
        var sb = new StringBuilder("<!doctype html><html><body>");
        for (var i = 0; i <= AppWorkspaceInliner.MaxAssets; i++)
        {
            var name = $"s{i}.js";
            files[$"app/{name}"] = Encoding.UTF8.GetBytes($"console.log({i});");
            sb.Append($"<script src=\"./{name}\"></script>");
        }
        sb.Append("</body></html>");

        var result = await AppWorkspaceInliner.InlineAsync(sb.ToString(), "app/index.html", Files(files));
        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain(AppWorkspaceInliner.MaxAssets.ToString());
    }

    [Fact]
    public async Task refuses_bundle_exceeding_five_mib_after_inlining()
    {
        var bigJs = new string('a', AppBundleLimits.MaxBundleBytes);
        var html = "<!doctype html><html><body><script src=\"./big.js\"></script></body></html>";
        var files = new Dictionary<string, byte[]>
        {
            ["app/big.js"] = Encoding.UTF8.GetBytes(bigJs),
        };

        var result = await AppWorkspaceInliner.InlineAsync(html, "app/index.html", Files(files));
        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("5 MiB");
    }

    [Fact]
    public async Task refuses_missing_referenced_asset()
    {
        var html = "<!doctype html><html><body><script src=\"./missing.js\"></script></body></html>";
        var result = await AppWorkspaceInliner.InlineAsync(html, "app/index.html", Files([]));

        result.IsValid.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("missing.js");
    }
}
