using System.Diagnostics;
using System.Text;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// What a tool's result has masked before it is kept or shown to a model (<see cref="KeyShapes.Mask"/>): what is shaped like a key,
/// and only that, the rest kept byte for byte. The examples are made up; each key-shaped one is split in the source so that it is
/// not itself a key in the repository.
/// </summary>
public class KeyShapeMaskTests
{
    private const string Removed = SecretForms.Removed;

    private static string Masked(string text) => KeyShapes.Mask(text, out _);

    [Theory]
    [MemberData(nameof(KeyShapeTests.AddressShapes), MemberType = typeof(KeyShapeTests))]
    public void every_shape_the_address_check_knows_is_masked_in_a_result(string key)
    {
        var masked = KeyShapes.Mask($"before {key} after", out var count);

        masked.ShouldNotContain(key);
        masked.ShouldStartWith("before ");
        masked.ShouldEndWith(" after");
        masked.ShouldContain(Removed);
        count.ShouldBe(1);
    }

    /// <summary>Each row: the text a result holds, and what is left of it once masked.</summary>
    public static TheoryData<string, string, string> MaskedShapes() => new()
    {
        // Keys of a well-known kind, beyond the address check's.
        { "Anthropic", "key: s" + "k-ant-api03-Ab1Cd2Ef3Gh4Ij5Kl6Mn7Op8Qr9St0", $"key: {Removed}" },
        { "Slack app token", "xa" + "pp-1-A0123456789-0123456789012-abcdef0123456789", Removed },
        { "Stripe live", "sk" + "_live_4eC39HqLyjWDarjtT1zdp7dc", Removed },
        { "Stripe restricted", "rk" + "_live_4eC39HqLyjWDarjtT1zdp7dc", Removed },
        { "Stripe test", "sk" + "_test_4eC39HqLyjWDarjtT1zdp7dc", Removed },
        { "npm", "np" + "m_abcdefghijklmnopqrstuvwxyz0123456789", Removed },
        { "age", "AGE-SEC" + "RET-KEY-1QQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQ", Removed },
        { "GitHub OAuth", "gh" + "o_abcdefghijklmnopqrstuvwxyz0123456789", Removed },
        { "JWT, whole", "token=ey" + "JhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJlX3Rlc3Q end", $"token={Removed} end" },
        { "sk- after a quote", "\"s" + "k-proj-Ab_cd-EFghIJklMNopQRst\"", $"\"{Removed}\"" },
        // Credential headers: the name and an authorization's scheme are kept.
        { "Authorization bearer", "Authorization: Bearer abc123.def456-ghi789", $"Authorization: Bearer {Removed}" },
        { "authorization basic, lower case", "authorization: basic dXNlcjpwYXNzd29yZA==", $"authorization: basic {Removed}" },
        { "Proxy-Authorization, upper case", "PROXY-AUTHORIZATION: Basic dXNlcjpwYXNzd29yZA==", $"PROXY-AUTHORIZATION: Basic {Removed}" },
        { "authorization, no scheme", "Authorization: 0123abcd4567efgh", $"Authorization: {Removed}" },
        { "curl -H", "curl -H \"Authorization: Bearer abc123def456ghi\" https://x.example/", $"curl -H \"Authorization: Bearer {Removed}\" https://x.example/" },
        { "JSON authorization", "{\"Authorization\": \"Bearer abc123def456ghi\"}", $"{{\"Authorization\": \"Bearer {Removed}\"}}" },
        { "x-api-key", "X-Api-Key: abcdef123456", $"X-Api-Key: {Removed}" },
        { "JSON x-api-key", "{'x-api-key': 'abcdef123456'}", $"{{'x-api-key': '{Removed}'}}" },
        { "x-auth-token", "x-auth-token: 0123456789abcdef", $"x-auth-token: {Removed}" },
        { "Cookie", "Cookie: session=abc123; theme=dark", $"Cookie: {Removed}" },
        { "Set-Cookie", "set-cookie: id=a3fWa; Expires=Thu, 21 Oct 2027 07:28:00 GMT\nnext line", $"set-cookie: {Removed}\nnext line" },
        // Private keys.
        { "RSA PEM", "a\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA0Z3VS5JJcds3xfn\n-----END RSA PRIVATE KEY-----\nb", $"a\n{Removed}\nb" },
        { "OpenSSH PEM", "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAA\n-----END OPENSSH PRIVATE KEY-----", Removed },
        { "PGP", "-----BEGIN PGP PRIVATE KEY BLOCK-----\n\nlQOYBF0AAAAB\n-----END PGP PRIVATE KEY BLOCK-----!", $"{Removed}!" },
        { "PEM cut off before its end", "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASC\nMIIEvQIBADANBgk(", $"{Removed}(" },
        { "PuTTY", "Private-Lines: 2\nAAAAgQCxyz0123456789abcdefABCDEF\nAAAAQQDxyz0123456789abcdefABCDEF\nPrivate-MAC: 00ff",
            $"Private-Lines: 2\n{Removed}Private-MAC: 00ff" },
        { "PEM key in base64", "client-key-data: " + Convert.ToBase64String(Encoding.ASCII.GetBytes("-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA0Z3VS5JJcds3xfn\n")),
            $"client-key-data: {Removed}" },
        // Passwords in addresses and connection strings: the rest of the address stays.
        { "database URL", "postgres://app:hunter2secret@db:5432/meshstead", $"postgres://app:{Removed}@db:5432/meshstead" },
        { "token as user, password", "https://x-access-token:abc123@github.com/org/repo", $"https://x-access-token:{Removed}@github.com/org/repo" },
        { "bare token as user", "git clone https://abcdefghijklmnop0123@github.com/org/repo", $"git clone https://{Removed}@github.com/org/repo" },
        { "ADO.NET", "Host=db;Username=app;Password=s3cretpw;Database=x", $"Host=db;Username=app;Password={Removed};Database=x" },
        { "SQL Server", "Server=db;Database=x;User Id=sa;Password=Pa55w0rd!;", $"Server=db;Database=x;User Id=sa;Password={Removed};" },
        { "libpq", "psql \"host=db user=app password=s3cretpw dbname=x\"", $"psql \"host=db user=app password={Removed} dbname=x\"" },
        { "password before its host", "Password=s3cretpw;Host=db", $"Password={Removed};Host=db" },
        // Credential fields, .env lines and the rest of review 1's keys.
        { "OAuth token response", "{\"access_token\":\"ya29.a0AfH6SMBx3kLzEXAMPLE0123456789abcdef\",\"refresh_token\":\"1//0gLxEXAMPLEtokenvalue0123456789\"}",
            $"{{\"access_token\":\"{Removed}\",\"refresh_token\":\"{Removed}\"}}" },
        { "AWS credentials file", "aws_access_key_id = AK" + "IAIOSFODNN7EXAMPLE\naws_secret_access_key = wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            $"aws_access_key_id = {Removed}\naws_secret_access_key = {Removed}" },
        { "env file", "SERVICE_API_KEY=abc123def456ghi789jkl012mno345\nexport DB_PASSWORD='s3cret-Passw0rd'", $"SERVICE_API_KEY={Removed}\nexport DB_PASSWORD='{Removed}'" },
        { "python password", "password = \"hunter2-Secret\"", $"password = \"{Removed}\"" },
        { "quoted ADO password", "Server=db;User Id=sa;Password=\"p@ss;w0rd!x\";", $"Server=db;User Id=sa;Password=\"{Removed}\";" },
        { "escaped JSON header", "{\"headers\":\"{\\\"Authorization\\\":\\\"Bearer abc123def456ghi789\\\"}\"}",
            $"{{\"headers\":\"{{\\\"Authorization\\\":\\\"Bearer {Removed}\\\"}}\"}}" },
        { "short URL password", "jdbc:mysql://db:3306/app?user=app&password=hunter2", $"jdbc:mysql://db:3306/app?user=app&password={Removed}" },
        { "SSH2 key", "---- BEGIN SSH2 ENCRYPTED PRIVATE KEY ----\nAAAAB3NzaC1yc2EAAAADAQABAAABAQCxyz0123456789\n---- END SSH2 ENCRYPTED PRIVATE KEY ----", Removed },
        { "docker auth", "{\"auths\":{\"ghcr.io\":{\"auth\":\"dXNlcjpnaHBfZmFrZXRva2VudmFsdWU=\"}}}", $"{{\"auths\":{{\"ghcr.io\":{{\"auth\":\"{Removed}\"}}}}}}" },
        { "Azure account key", "AccountName=acct;AccountKey=Zm9vYmFyYmF6cXV4MDEyMzQ1Njc4OWFiY2RlZg==;EndpointSuffix=core.windows.net",
            $"AccountName=acct;AccountKey={Removed};EndpointSuffix=core.windows.net" },
        { "AWS temporary key", "AS" + "IAIOSFODNN7EXAMPLE", Removed },
        // Credentials a developer's config holds (review 2): masked; a plain dev word beside them is not.
        { "compose map and tfvars", "MYSQL_ROOT_PASSWORD: rootpass123\nMYSQL_PASSWORD: wordpress\ndb_password = \"SuperSecret123!\"",
            $"MYSQL_ROOT_PASSWORD: {Removed}\nMYSQL_PASSWORD: wordpress\ndb_password = \"{Removed}\"" },
        // Passwords that are not dev words: a long lower-case word, an app password (16 letters, or groups of one length), anywhere.
        { "long word and app passwords", "postgres://admin:supersecretpassword@prod-db.example.com/app\nimaps://me%40gmail.com:qwhzkfmprtxvbnly@imap.gmail.com\n"
            + "https://x.example/login?password=qwhzkfmprtxvbnly\nHost=db;Password=qwhzkfmprtxvbnly;\nICLOUD_PASSWORD=abcd-efgh-ijkl-mnop\n"
            + "{\"password\": \"abcd-efgh-ijkl-mnop\"}\nsmtp://me:abcd-efgh-ijkl-mnop@smtp.example.com\npassword: SuperSecretPassword",
            $"postgres://admin:{Removed}@prod-db.example.com/app\nimaps://me%40gmail.com:{Removed}@imap.gmail.com\n"
            + $"https://x.example/login?password={Removed}\nHost=db;Password={Removed};\nICLOUD_PASSWORD={Removed}\n"
            + $"{{\"password\": \"{Removed}\"}}\nsmtp://me:{Removed}@smtp.example.com\npassword: {Removed}" },
        { "YAML flow map: the brace stays", "db: {user: app, password: hunter2secret}", $"db: {{user: app, password: {Removed}}}" },
        { "docker run and an app password", "docker run -e POSTGRES_PASSWORD=mysecretpassword -d postgres\nIMAP_PASSWORD=qwhzkfmprtxvbnly",
            $"docker run -e POSTGRES_PASSWORD={Removed} -d postgres\nIMAP_PASSWORD={Removed}" },
        { "Telegram bot token", "bot 123456789:AAH" + "dQwlZ9k8vP3xR2mN7bT5yU1cE4fG6hJ0kL", $"bot {Removed}" },
        // Query and fragment parameters that name a credential.
        { "OAuth code", "https://x.example/cb?code=4%2F0AfJohXabcdef123456&state=xyz", $"https://x.example/cb?code={Removed}&state=xyz" },
        { "access token in a fragment", "https://x.example/#access_token=abcdef123456&expires_in=3600", $"https://x.example/#access_token={Removed}&expires_in=3600" },
        { "signed URL, upper case", "https://s3.example/o?X-Amz-Signature=0123456789abcdef", $"https://s3.example/o?X-Amz-Signature={Removed}" },
    };

    [Theory]
    [MemberData(nameof(MaskedShapes))]
    public void a_key_shaped_thing_is_masked_and_the_rest_kept(string what, string text, string expected)
    {
        Masked(text).ShouldBe(expected, what);
    }

    /// <summary>Each row: text a result holds that is not a key, and must come back exactly as it was.</summary>
    public static TheoryData<string, string> Ordinary() => new()
    {
        { "sha256", "sha256 e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" },
        { "git commit", "commit 0123456789abcdef0123456789abcdef01234567 (short a1b2c3d)" },
        { "commit address", "https://github.com/org/repo/commit/0123456789abcdef0123456789abcdef01234567" },
        { "UUID", "id 3f2504e0-4f89-41d3-9a0c-0305e82c3301 and 3F2504E0-4F89-41D3-9A0C-0305E82C3301" },
        { "base64 text", Convert.ToBase64String(Encoding.UTF8.GetBytes("Meshstead keeps the rest of the text exactly as it was, every byte of it.")) },
        { "base64 JSON", Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"name\":\"jeff\",\"role\":\"admin\",\"rooms\":[1,2,3]}")) },
        { "long ids", "msg_01HwjZkVerD1h1gUTEJYzTox cus_NffrFeUfNV2Hib ch_3MmlLrLkdIwHu7ix0snN0B15 1234567890123456789" },
        { "upper-case id", "AKIA_IS_NOT_THIS ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789" },
        { "words with sk- inside", "task-management-for-small-teams risk-assessment-template-2024 mask-your-data-with-something" },
        { "prose", "The authorization: pending. A cookie: yes. Set the password in Settings, then the key and token pages." },
        { "code that names a header", "fetch(url, { headers: { 'x-api-key': apiKey, Authorization: `Bearer ${token}` } })" },
        { "python header", "headers = {\"Authorization\": f\"Bearer {token}\", \"x-api-key\": self.key}" },
        { "a variable for the token", "curl -H \"Authorization: Bearer $TOKEN\" https://x.example/" },
        { "addresses", "https://example.com:8443/path?q=1&page=2 ssh://git@github.com/org/repo https://jeff@example.com/" },
        { "short query values", "https://x.example/?code=200&key=a1&token=" },
        { "a certificate", "-----BEGIN CERTIFICATE-----\nMIIBszCCAVmgAwIBAgIUJ\n-----END CERTIFICATE-----\n-----BEGIN PUBLIC KEY-----\nMFkwEw\n-----END PUBLIC KEY-----" },
        { "a certificate in base64", Convert.ToBase64String(Encoding.ASCII.GetBytes("-----BEGIN CERTIFICATE-----\nMIIBszCCAVmgAwIBAgIUJ0123456789\n")) },
        { "a connection-string password with no host", "pwd=hunter2secret is not a connection string" },
        // A review's realistic text (review 1): none is a key.
        { "docker digest", "nginx@sha256:0d17b565c37bcbd895e9d92315a05c1c3c9a29f762b011a10c54a66cd53c9b31" },
        { "npm integrity", "\"integrity\": \"sha512-9e8c1Fh2KxPZ9lQx3YqGJ3s8f5b1aC4h6hJ0UuF6wE7Q3RvK1t2L0yW8eZ1nXq3u2Fz5y4Q8r7v6t5s4p3o2n==\"" },
        { "png data uri", "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==" },
        { "json token-ish names", "{\"max_tokens\": 4096, \"token_count\": 1234, \"tokenizer\": \"cl100k_base\", \"password_policy\": \"min-length-12\"}" },
        { "markdown table", "| key | value |\n|---|---|\n| timeout | 30s |\n| retries | 3 |" },
        { "stack trace", "   at Meshstead.Tools.ExecuteToolHandler.InvokeAsync(ITool tool, ExecuteTool cmd) in /src/Meshstead.Tools/ExecuteToolHandler.cs:line 273" },
        { "chat links", "https://myteam.slack.com/archives/C01ABCDEF23/p1700000000123456 https://discord.com/channels/123456789012345678/234567890123456789/345678901234567890" },
        { "s3 url", "https://my-bucket.s3.us-east-1.amazonaws.com/reports/2026/11/summary-final-v2.pdf" },
        { "python env read", "token = os.environ[\"HA_TOKEN\"]\nheaders = {\"Authorization\": \"Bearer \" + token}" },
        { "yaml token url", "auth:\n  type: oauth\n  token_url: https://auth.example.com/oauth/token" },
        { "slovak locale path", "https://www.example.com/sk-SK-podpora-nastavenie-uctu-a-fakturacia" },
        { "event session link", "https://conf.example/talks?session=2024-spring-conference" },
        { "prose authorization", "authorization: required-for-all-endpoints" },
        { "prose basic", "Basic usage: authorization: basic settings for it" },
        { "jpeg base64", "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/" },
        { "api docs placeholder", "Pass your key as ?api_key=YOUR_API_KEY in every request." },
        // The looser rules' values that are not keys: a number, a placeholder, a word, an address, code, a variable.
        { "env limits", "MAX_TOKENS=100000000\nTOKEN_URL=https://auth.example/token\nGITHUB_TOKEN=${{ secrets.GITHUB_TOKEN }}\nSECRET_NAME=REPLACE_ME" },
        { "field words and code", "password: required\ntoken = getToken(user)\n\"secret\": \"<your-secret>\"\napi_key: ********" },
        // Code and config that name a credential without holding one (review 2's table): left exactly as it is.
        { "code that reads a credential", "const token = response.data.token;\nvar page = await store.LoadAsync(id, token: cancellationToken);\n"
            + "const secret = process.env.JWT_SECRET!;\nconst apiKey = process.env.API_KEY ?? '';\nsecret = cfg.Secret\ntoken = var.github_token\n"
            + "auth = request.user.auth_backend\nclient = Client(api_key=settings.OPENAI_KEY, secret=config.client_secret)" },
        { "types named for a credential", "interface Session {\n  token: AccessToken;\n  secret: SecretString;\n  password: HashedPassword;\n}\n"
            + "def login(username: str, password: SecretStr) -> Token:\n    auth: AuthBackend = get_backend()" },
        { "env names that are not credentials", "SECRET_MANAGER_REGION=us-east-1\nTOKEN_ENDPOINT=/oauth2/v1/token\nPASSWORD_POLICY=strong-v2\n"
            + "SECRETS_DIR=/run/secrets/app\nGOOGLE_APPLICATION_CREDENTIALS=/home/dev/.config/gcloud/application_default_credentials.json" },
        { "placeholders in config", "SECRET_KEY=your-secret-key-here\nSTRIPE_SECRET_KEY=sk_test_xxx\nSESSION_SECRET=replace_me_in_prod\nJWT_SECRET=changeme\n"
            + "Server=tcp:db,1433;Database=app;User ID=app;Password={your_password};\nauth: /oauth/authorize\nsecret: client-secret-from-vault\n"
            + "WARN auth: falling_back_to_anonymous" },
        { "shell defaults and a quoted placeholder phrase", "redis-server --requirepass ${REDIS_PASSWORD:-changeme}\n"
            + "POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:-postgres}\nJWT_SECRET=${JWT_SECRET:-dev-secret-value}\n"
            + "\"Jwt\": { \"Secret\": \"dev-only-secret-change-me-please\" }" },
        { "dev config", "POSTGRES_PASSWORD=postgres\nDATABASE_URL=postgres://app:app@localhost:5432/app\n"
            + "Host=localhost;Database=app;Username=app;Password=app\n\"Smtp\": { \"Password\": \"mailhog\" }" },
        // A held secret already taken out: what stands in its place is not masked again.
        { "the marker", $"Authorization: Bearer {Removed} and https://u:{Removed}@x.example/ and Host=db;Password={Removed};Database=x" },
    };

    [Theory]
    [MemberData(nameof(Ordinary))]
    public void what_is_not_a_key_is_left_exactly_as_it_was(string what, string text)
    {
        var masked = KeyShapes.Mask(text, out var count);

        masked.ShouldBe(text, what);
        count.ShouldBe(0, what);
    }

    [Fact]
    public void several_keys_are_each_masked_and_counted()
    {
        var text = "a gh" + "p_abcdefghijklmnopqrstuvwxyz0123456789 b Authorization: Bearer abc123def456ghi c postgres://u:hunter2secret@db d";

        var masked = KeyShapes.Mask(text, out var count);

        masked.ShouldBe($"a {Removed} b Authorization: Bearer {Removed} c postgres://u:{Removed}@db d");
        count.ShouldBe(3);
    }

    [Fact]
    public void a_key_split_by_ansi_colour_is_masked_in_an_answer()
    {
        // grep --color puts escapes inside what it matched: an answer is cleaned without them.
        var coloured = "gh" + "p_Zq9Xw8Vu7\u001b[01;31mTs6Rq5Po4Nm3Lk2Jh1Gf0Ed9Cb8A\u001b[m done";

        AnswerText.Clean(coloured, HeldSecrets.Of([]), out _, out var masked).ShouldBe($"{Removed} done");
        masked.ShouldBe(1);
    }

    /// <summary>
    /// Hostile input of a megabyte, each kind built to make a backtracking matcher slow on one of the masks. Idle, each kind takes
    /// well under a second; with <see cref="System.Text.RegularExpressions.RegexOptions.NonBacktracking"/> removed, the first kind
    /// alone ("a long sk- body") ran past 140 s. The limit leaves room for a busy machine (10.9 s was seen) and still fails that.
    /// </summary>
    [Fact]
    public void a_megabyte_of_hostile_text_is_masked_quickly()
    {
        KeyShapes.Mask("warm", out _);
        foreach (var kind in HostileKinds)
        {
            var text = Hostile(kind, 1_000_000);
            var clock = Stopwatch.StartNew();
            KeyShapes.Mask(text, out _);
            clock.Stop();
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), $"{kind}: {clock.ElapsedMilliseconds} ms");
        }
    }

    internal static readonly string[] HostileKinds =
    [
        "a long sk- body", "sk- glued again and again", "BEGIN lines with no END", "header names with no value", "schemes with no user-info",
        "connection keys with no password", "query names with no value", "field names with no value", "env names with no value",
        "random printable text",
    ];

    internal static string Hostile(string kind, int length)
    {
        string Repeat(string unit) => new StringBuilder(length + unit.Length).Insert(0, unit, length / unit.Length + 1).ToString(0, length);
        return kind switch
        {
            "a long sk- body" => " s" + "k-" + new string('a', length),
            "sk- glued again and again" => Repeat("xs" + "k-"),
            "BEGIN lines with no END" => Repeat("-----BEGIN PRIVATE KEY-----\n"),
            "header names with no value" => Repeat("Authorization: x-api-key: Cookie: "),
            "schemes with no user-info" => Repeat("a://b:c"),
            "connection keys with no password" => Repeat("host=db;"),
            "query names with no value" => Repeat("?code=&key=&token="),
            "field names with no value" => Repeat("\"password\": token= secret: "),
            "env names with no value" => Repeat("export API_KEY_SECRET_TOKEN="),
            "random printable text" => Random(length),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static string Random(int length)
    {
        var random = new System.Random(42);
        var chars = new char[length];
        for (var i = 0; i < length; i++) chars[i] = (char)random.Next(32, 127);
        return new string(chars);
    }
}
