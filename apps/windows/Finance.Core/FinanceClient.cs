using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Finance.Core;

public sealed class FinanceApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

public sealed class FinanceClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http;
    private readonly CookieContainer cookies = new();
    private SessionIdentity? identity;
    public Uri Origin { get; }
    private string SessionCookieName => Origin.Scheme == Uri.UriSchemeHttps
        ? "__Secure-better-auth.session_token" : "better-auth.session_token";

    public FinanceClient(Uri origin) : this(origin, useCookies: true) { }

    private FinanceClient(Uri origin, bool useCookies)
    {
        Origin = ParseOrigin(origin.AbsoluteUri);
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = useCookies, CookieContainer = cookies })
        { BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(35), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
    }

    public static Uri ParseOrigin(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !uri.IsLoopback)) ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || input.Contains('\\'))
            throw new ArgumentException("Enter a Finance server origin, such as https://finance.example.com, with no path or query. HTTP is only allowed on loopback.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    public async Task SignInAsync(string username, string password, CancellationToken ct)
    {
        identity = null;
        using var login = await SendAsync("api/auth/sign-in/username", HttpMethod.Post,
            new { username, password, rememberMe = Origin.Scheme == Uri.UriSchemeHttps }, ct);
        var verified = await ReadIdentityAsync(ct);
        if (!string.Equals(username, verified.Username, StringComparison.OrdinalIgnoreCase)) throw RejectedSession();
        identity = verified;
    }

    public static async Task<FinanceClient> RestoreAsync(Uri origin, RememberedSession saved, CancellationToken ct)
    {
        var candidate = new FinanceClient(origin);
        try
        {
            if (candidate.Origin.Scheme != Uri.UriSchemeHttps || !saved.IsUsable ||
                !string.Equals(candidate.Origin.AbsoluteUri, saved.Origin, StringComparison.Ordinal))
                throw RejectedSession();
            candidate.cookies.Add(candidate.Origin, new Cookie(candidate.SessionCookieName, saved.Cookie, "/")
            {
                Secure = true, HttpOnly = true
            });
            var verified = await candidate.ReadIdentityAsync(ct);
            if (verified.AccountId != saved.AccountId || verified.SessionId != saved.SessionId || verified.Username != saved.Username)
                throw RejectedSession();
            candidate.identity = verified;
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    public RememberedSession? CaptureSession()
    {
        if (Origin.Scheme != Uri.UriSchemeHttps || identity is not { } verified ||
            cookies.GetCookies(Origin)[SessionCookieName] is not { Path: "/", Secure: true, Expired: false } cookie) return null;
        var saved = new RememberedSession(Origin.AbsoluteUri, verified.AccountId, verified.Username, verified.SessionId,
            cookie.Value, verified.ExpiresAt);
        return saved.IsUsable ? saved : null;
    }

    public async Task RefreshSessionAsync(CancellationToken ct)
    {
        var prior = identity ?? throw RejectedSession();
        var verified = await ReadIdentityAsync(ct);
        if (verified.AccountId != prior.AccountId || verified.SessionId != prior.SessionId || verified.Username != prior.Username)
            throw RejectedSession();
        ct.ThrowIfCancellationRequested();
        identity = verified;
    }

    private async Task<SessionIdentity> ReadIdentityAsync(CancellationToken ct)
    {
        using var response = await SendAsync("api/auth/get-session?disableCookieCache=true", HttpMethod.Get, null, ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        if (body.ValueKind == JsonValueKind.Null) throw RejectedSession();
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("user", out var user) ||
            user.ValueKind != JsonValueKind.Object || !body.TryGetProperty("session", out var session) ||
            session.ValueKind != JsonValueKind.Object || TextField(user, "id") is not { } id ||
            TextField(user, "username") is not { } username || TextField(session, "id") is not { } sessionId ||
            !session.TryGetProperty("expiresAt", out var expiry) || expiry.ValueKind != JsonValueKind.String ||
            !expiry.TryGetDateTimeOffset(out var expiresAt)) throw new JsonException("Invalid Finance session response.");
        if (TextField(session, "userId") != id || expiresAt <= DateTimeOffset.UtcNow) throw RejectedSession();
        return new(id, username, sessionId, expiresAt);
    }

    private static string? TextField(JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
        field.GetString() is { Length: > 0 } text ? text : null;

    private static FinanceApiException RejectedSession() => new(HttpStatusCode.Unauthorized,
        "Finance could not verify this session. Sign in again.");

    private sealed record SessionIdentity(string AccountId, string Username, string SessionId, DateTimeOffset ExpiresAt);

    public async Task SignOutAsync(CancellationToken ct)
    {
        var original = cookies.GetCookies(Origin)[SessionCookieName];
        identity = null;
        if (original is not { Path: "/", Expired: false } ||
            (Origin.Scheme == Uri.UriSchemeHttps && !original.Secure)) throw UnconfirmedSignOut();

        // Better Auth clears the response cookie even when the database delete fails.
        // Supply exactly the same original cookie for both requests, ignoring any Set-Cookie.
        var header = $"{SessionCookieName}={original.Value}";
        original.Expired = true;
        using var revoker = new FinanceClient(Origin, useCookies: false);
        using var response = await revoker.SendAsync("api/auth/sign-out", HttpMethod.Post, new { }, ct, header);
        using var readback = await revoker.SendAsync("api/auth/get-session?disableCookieCache=true&disableRefresh=true",
            HttpMethod.Get, null, ct, header);
        if (readback.StatusCode != HttpStatusCode.OK ||
            !string.Equals(readback.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw UnconfirmedSignOut();
        var body = await readback.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        if (body.ValueKind != JsonValueKind.Null) throw UnconfirmedSignOut();
    }

    private static FinanceApiException UnconfirmedSignOut() => new(HttpStatusCode.Conflict, "Server sign-out was not confirmed.");

    public async Task<Account[]> AccountsAsync(CancellationToken ct) =>
        Required((await Get<AccountsResponse>("api/accounts", ct)).Accounts);
    public Task<Overview> OverviewAsync(CancellationToken ct) => Get<Overview>("api/accounts/net-worth", ct);
    public Task<Ledger> TransactionsAsync(bool recent, CancellationToken ct) =>
        Get<Ledger>(recent ? "api/accounts/transactions" : "api/accounts/transactions/all", ct);
    public async Task<AccountDetail> AccountAsync(string id, CancellationToken ct)
    {
        var result = await Get<AccountDetail>($"api/accounts/{Segment(id)}/transactions", ct);
        if (result.Account?.Id != id) throw new JsonException("Account identity did not match the request.");
        return result;
    }
    public async Task<InvestmentSnapshot[]> InvestmentsAsync(string id, CancellationToken ct) =>
        Required((await Get<InvestmentResponse>($"api/accounts/{Segment(id)}/investments", ct)).Snapshots);
    public async Task<Property[]> PropertiesAsync(CancellationToken ct) =>
        Required((await Get<PropertiesResponse>("api/real-estate", ct)).Properties);
    public Task<ImportPreview> PreviewAsync(string id, ImportFile file, CancellationToken ct) =>
        Read<ImportPreview>($"api/accounts/{Segment(id)}/import/preview", HttpMethod.Post, file, ct);
    public Task<ImportResult> CommitAsync(string id, ImportFile file, ImportPreview preview, CancellationToken ct)
    {
        if (preview.Errors is not { Length: 0 } || preview.Importable <= 0 || string.IsNullOrWhiteSpace(preview.PreviewToken))
            throw new ArgumentException("Run a valid import preview before saving.");
        return Read<ImportResult>($"api/accounts/{Segment(id)}/import", HttpMethod.Post,
            new { file.FileName, file.Content, file.Csv, preview.PreviewToken }, ct);
    }

    private static string Segment(string value) => !string.IsNullOrWhiteSpace(value) && value is not "." and not ".."
        ? Uri.EscapeDataString(value) : throw new ArgumentException("Invalid account ID.");
    private static T Required<T>(T? value) where T : class => value ?? throw new JsonException("Missing Finance data.");
    private Task<T> Get<T>(string path, CancellationToken ct) where T : class => Read<T>(path, HttpMethod.Get, null, ct);
    private async Task<T> Read<T>(string path, HttpMethod method, object? body, CancellationToken ct) where T : class
    {
        using var response = await SendAsync(path, method, body, ct);
        return Required(await response.Content.ReadFromJsonAsync<T>(Json, ct));
    }

    private async Task<HttpResponseMessage> SendAsync(string path, HttpMethod method, object? body, CancellationToken ct,
        string? sessionCookie = null)
    {
        if (!path.StartsWith("api/auth/", StringComparison.Ordinal) && identity is null) throw RejectedSession();
        var destination = new Uri(Origin, path);
        if (destination.GetLeftPart(UriPartial.Authority) != Origin.GetLeftPart(UriPartial.Authority))
            throw new ArgumentException("A Finance request cannot leave the configured server origin.");
        using var request = new HttpRequestMessage(method, destination);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        if (sessionCookie is not null) request.Headers.Add("Cookie", sessionCookie);
        if (body is not null)
        {
            request.Headers.Add("Origin", Origin.GetLeftPart(UriPartial.Authority));
            request.Content = JsonContent.Create(body, options: Json);
        }
        var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        // Never display raw proxy/authorization responses, which can echo request data.
        var message = status switch
        {
            HttpStatusCode.Unauthorized => "Finance rejected the sign-in or your session expired.",
            HttpStatusCode.Forbidden => "The Finance server denied the request. Check the configured server origin.",
            HttpStatusCode.NotFound => "The Finance resource was not found.",
            HttpStatusCode.Conflict => "The Finance data changed. Refresh or run the import preview again.",
            HttpStatusCode.RequestEntityTooLarge => "The Finance server rejected a request that was too large.",
            _ when (int)status is >= 300 and < 400 => "The server redirected the request. Enter the final Finance origin directly.",
            _ => $"Finance could not complete the request (HTTP {(int)status})."
        };
        throw new FinanceApiException(status, message);
    }

    public void Dispose() => http.Dispose();
}

public sealed record Account(string Id, string Name, string InstitutionName, string? Type, string? Subtype, string? Mask,
    decimal? CurrentBalance, string? CurrencyCode, string? Source, bool CanImport, string? ProviderAccountId, BalanceReference? BalanceReference)
{
    public bool CanImportTransactions => Source == "manual" && CanImport;
}
public sealed record BalanceReference(decimal Amount, string Date, bool Verified);
public sealed record AccountDetail([property: JsonRequired] Account Account, [property: JsonRequired] Transaction[] Transactions);
public sealed record Ledger([property: JsonRequired] Transaction[] Transactions, [property: JsonRequired] Account[] Accounts);
public sealed record Transaction(string? Date, string? Name, decimal? Amount, bool? Pending,
    [property: JsonPropertyName("iso_currency_code")] string? CurrencyCode,
    [property: JsonPropertyName("unofficial_currency_code")] string? UnofficialCurrencyCode,
    [property: JsonPropertyName("account_id")] string? AccountId);
public sealed record Overview([property: JsonRequired] decimal? Total, [property: JsonRequired] int AccountCount,
    int ExcludedAccountCount, int UnknownBalanceCount, [property: JsonRequired] NetWorthPoint[] Points);
public sealed record NetWorthPoint(string Date, decimal Total, string? Source);
public sealed record Property(string Id, string Address, [property: JsonRequired] Estimate[] Estimates);
public sealed record Estimate(decimal Amount, long CreatedAt, string? Provider, string? SourceNotes);
public sealed record InvestmentSnapshot(string ValuationDate, string Source, decimal AccountValue, decimal CashBalance,
    [property: JsonRequired] Holding[] Holdings);
public sealed record Holding(string Symbol, string Name, decimal MarketValue, bool IsCash);
public sealed record CsvOptions(string DateFormat, string AmountConvention);
public sealed record ImportFile(string FileName, string Content, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CsvOptions? Csv);
public sealed record ImportPreview([property: JsonRequired] string[] Errors, string[]? Notes,
    [property: JsonRequired] Transaction[] Transactions, int Total, int Duplicates,
    [property: JsonRequired] int Importable, bool PreviewTruncated, string? PreviewToken, BalanceImpact? BalanceImpact);
public sealed record BalanceImpact(decimal? StartingBalance, decimal? BalanceAfterImport, int HistoricalCount,
    int AppliedCount, string? Reason);
public sealed record ImportResult([property: JsonRequired] int Imported, [property: JsonRequired] int Skipped);
internal sealed record AccountsResponse(Account[] Accounts);
internal sealed record PropertiesResponse(Property[] Properties);
internal sealed record InvestmentResponse(InvestmentSnapshot[] Snapshots);
