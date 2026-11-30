using System.Diagnostics;
using System.Runtime.Versioning;
using Finance.App;
using Finance.Core;
using Microsoft.Win32;

static void Check(bool condition, string reason)
{
    if (!condition) throw new Exception(reason);
}

static async Task Reject(Func<Task> attempt, string reason)
{
    try { await attempt(); throw new Exception(reason); }
    catch (FinanceApiException error) when (error.Status == System.Net.HttpStatusCode.Unauthorized) { }
}

if (OperatingSystem.IsWindows() && args is ["--read-validation-vault", var validationTarget])
{
    var savedRecord = new WindowsSessionVault(validationTarget, ValidationIntentPath(validationTarget)).Load() ?? throw new Exception("Fresh process could not read the credential");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var reopened = await FinanceClient.RestoreAsync(FinanceClient.ParseOrigin(savedRecord.Origin), savedRecord, deadline.Token);
    Check((await reopened.AccountsAsync(deadline.Token)).Single().Name == "Imported checking", "Fresh process restored the wrong account");
    return;
}

if (OperatingSystem.IsWindows() && args is ["--assert-marked-validation-vault", var markedTarget])
{
    var vault = new WindowsSessionVault(markedTarget, ValidationIntentPath(markedTarget));
    var savedRecord = vault.Load() ?? throw new Exception("Fixture must retain the original credential across process exit");
    Check(vault.IsSignedOut(savedRecord), "New process did not find the durable intent for the retained credential");
    Check(!vault.Replace(savedRecord, savedRecord), "Restart could publish a marked session");
    return;
}

if (OperatingSystem.IsWindows() && args is ["--vault-only"])
{
    var fixture = new RememberedSession("https://127.0.0.1/", "fixture-owner", "fixture", "fixture-session",
        "fixture-cookie", DateTimeOffset.UtcNow.AddHours(1));
    await CheckVault(fixture, fixture with { AccountId = "other-owner", SessionId = "other-session" }, null, CancellationToken.None);
    return;
}

foreach (var invalid in new[] { "http://example.com", "http://127.example.com", "https://u:***@example.com", "https://example.com/path", "https://example.com?x=1", "https://example.com/#fragment" })
{
    try { _ = FinanceClient.ParseOrigin(invalid); throw new Exception("Accepted an invalid server URL"); }
    catch (ArgumentException) { }
}
Check(FinanceClient.ParseOrigin("https://example.com:8443/").Authority == "example.com:8443", "port preserved");
Check(FinanceClient.ParseOrigin("http://[::1]:8080/").IsLoopback, "loopback accepted");
if (args is ["--insecure-restore", var loopback])
{
    var origin = FinanceClient.ParseOrigin(loopback);
    var legacy = new RememberedSession(origin.AbsoluteUri, "fixture-account", "fixture", "fixture-session", "fixture-cookie", DateTimeOffset.UtcNow.AddHours(1));
    await Reject(() => FinanceClient.RestoreAsync(origin, legacy, CancellationToken.None), "Durable replay over HTTP was not rejected locally");
    Console.WriteLine("HTTP durable replay was denied before authentication.");
    return;
}
if (args is ["--interactive-http", var interactiveOrigin])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var interactive = new FinanceClient(FinanceClient.ParseOrigin(interactiveOrigin));
    await interactive.SignInAsync("nativeowner", Environment.GetEnvironmentVariable("FINANCE_FIXTURE_PASSWORD")!, deadline.Token);
    Check((await interactive.AccountsAsync(deadline.Token)).Single().Name == "Imported checking", "Loopback interactive sign-in failed");
    Check(interactive.CaptureSession() is null, "HTTP interactive sign-in produced a persistable cookie");
    await interactive.SignOutAsync(deadline.Token);
    await Reject(() => interactive.AccountsAsync(deadline.Token), "Signed-out interactive client read private data");
    Console.WriteLine("Interactive loopback HTTP passed without a persistable session.");
    return;
}
if (args.Length == 0) return;
var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45)).Token;
using var client = new FinanceClient(FinanceClient.ParseOrigin(args[0]));
using var other = new FinanceClient(FinanceClient.ParseOrigin(args[0]));
var password = Environment.GetEnvironmentVariable("FINANCE_FIXTURE_PASSWORD")!;
await client.SignInAsync("nativeowner", password, cancellation);
await other.SignInAsync("nativeother", password, cancellation);
var accounts = await client.AccountsAsync(cancellation);
var account = accounts.Single();
Check(account.Name == "Imported checking" && account.CurrentBalance == 174.39m, "seeded account");
Check((await other.AccountsAsync(cancellation)).Length == 0, "isolated cookies");
Check((await client.OverviewAsync(cancellation)).Total == 174.39m, "overview");
Check((await client.PropertiesAsync(cancellation)).Single().Estimates.Single().Amount == 250000m, "real estate estimates");
Check((await client.AccountAsync(account.Id, cancellation)).Transactions.Length == 0, "empty ledger before preview");
var import = new ImportFile("checking.csv", "Date,Description,Amount\n2024-01-02,Sample merchant,-7.25\n", new("ymd", "inflow-positive"));
var preview = await client.PreviewAsync(account.Id, import, cancellation);
Check(preview.Errors.Length == 0 && preview.Importable == 1 && preview.Transactions[0].Amount == 7.25m, "preview and outflow sign");
Check((await client.AccountAsync(account.Id, cancellation)).Transactions.Length == 0, "preview is nonmutating");
try { await client.CommitAsync(account.Id, import, preview with { PreviewToken = "stale" }, cancellation); throw new Exception("Accepted stale preview"); }
catch (FinanceApiException error) when (error.Status == System.Net.HttpStatusCode.Conflict) { }
Check((await client.CommitAsync(account.Id, import, preview, cancellation)).Imported == 1, "confirmed import");
Check((await client.AccountAsync(account.Id, cancellation)).Transactions.Single().Name == "Sample merchant", "account ledger readback");
Check((await client.TransactionsAsync(false, cancellation)).Transactions.Single().Amount == 7.25m, "global ledger readback");
Check((await client.PreviewAsync(account.Id, import, cancellation)).Importable == 0, "duplicate preview");
var saved = client.CaptureSession() ?? throw new Exception("Sign-in did not produce a persistent session");
var otherSaved = other.CaptureSession() ?? throw new Exception("Second account did not produce a persistent session");
if (OperatingSystem.IsWindows())
    await CheckVault(saved, otherSaved, "--read-validation-vault", cancellation);

static string ValidationIntentPath(string target)
{
    const string prefix = "EveryoneSoftware.Finance/Validation/";
    Check(target.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(target[prefix.Length..], "N", out _),
        "Non-fixture vault target");
    return $@"Software\EveryoneSoftware\Finance\Validation\{target[prefix.Length..]}";
}

[SupportedOSPlatform("windows")]
static async Task CheckVault(RememberedSession saved, RememberedSession otherSaved, string? onlineChild, CancellationToken ct)
{
    var target = $"EveryoneSoftware.Finance/Validation/{Guid.NewGuid():N}";
    var intentPath = ValidationIntentPath(target);
    var vault = new WindowsSessionVault(target, intentPath);
    async Task RunChild(string mode)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(target);
        start.Environment.Remove("FINANCE_FIXTURE_PASSWORD");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var child = Process.Start(start) ?? throw new Exception("Could not launch fresh API client");
        await child.WaitForExitAsync(deadline.Token);
        Check(child.ExitCode == 0, "Fresh API client failed its vault check");
    }
    try
    {
        Check(vault.Load() is null, "Disposable credential already exists");
        Check(vault.Save(saved), "Windows rejected a fresh session");
        Check(new WindowsSessionVault(target, intentPath).Load() == saved, "Windows vault did not return the bound record");
        if (onlineChild is not null) await RunChild(onlineChild);
        var next = saved with { ExpiresAt = saved.ExpiresAt.AddMinutes(1) };
        Check(vault.Replace(saved, next), "Windows vault rejected an in-scope renewal");
        Check(!vault.Replace(saved, otherSaved), "Stale renewal overwrote a newer credential");
        Check(!vault.Replace(next, otherSaved), "Renewal changed the bound account");
        vault.RemoveMatching(otherSaved);
        Check(vault.Load() == next, "Signing out of another account cleared this credential");
        vault.MarkSignedOut(saved);
        Check(!vault.RemoveMatching(saved), "A stale envelope deleted a newer record for the same session");
        await RunChild("--assert-marked-validation-vault");
        Check(!vault.Save(saved), "Sign-in storage resurrected a marked session");
        Check(vault.Save(otherSaved) && !vault.IsSignedOut(otherSaved), "The marker blocked a replacement session");
        vault.RemoveMatching(next);
        Check(vault.Load() == otherSaved, "A stale sign-out removed the replacement credential");
        vault.RemoveMatching(otherSaved);
        Check(vault.Load() is null, "Local sign-out left a restorable Windows credential");
        Check(!vault.Replace(next, next), "An in-flight renewal resurrected a removed credential");
        Console.WriteLine("Native Windows storage checks passed: cross-process sign-out intent, exact removal and replacement safety.");
    }
    finally
    {
        if (vault.Load() is { } fixture) vault.RemoveMatching(fixture);
        Registry.CurrentUser.DeleteSubKeyTree(intentPath, throwOnMissingSubKey: false);
    }
}
client.Dispose();
using (var newClient = new FinanceClient(client.Origin))
    await Reject(() => newClient.AccountsAsync(cancellation), "An unverified client read private data");
await Reject(() => FinanceClient.RestoreAsync(client.Origin, saved with { Cookie = otherSaved.Cookie }, cancellation),
    "Restored a different server account");
await Reject(() => FinanceClient.RestoreAsync(client.Origin, saved with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }, cancellation),
    "Restored a locally expired session");

if (args.Length > 1)
{
    using var control = new HttpClient { BaseAddress = new Uri(args[1]) };
    async Task Control(string path, string id = "")
    {
        using var reply = await control.PostAsync(path, new StringContent(id), cancellation);
        reply.EnsureSuccessStatusCode();
    }

    await Reject(() => FinanceClient.RestoreAsync(control.BaseAddress, saved, cancellation), "Sent session to a different port");
    await Control("offline");
    try
    {
        using var offline = await FinanceClient.RestoreAsync(client.Origin, saved, cancellation);
        throw new Exception("An offline server verified a session");
    }
    catch (HttpRequestException) { }
    await Control("online");
    using (var reopened = await FinanceClient.RestoreAsync(client.Origin, saved, cancellation))
        Check((await reopened.AccountsAsync(cancellation)).Single().Id == account.Id, "Retry restored the wrong ledger");

    // Force the real Better Auth rolling-renewal threshold, without sleep or changing production settings.
    await Control("age", saved.SessionId);
    var older = saved with { ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) };
    using (var reopening = await FinanceClient.RestoreAsync(client.Origin, older, cancellation))
    {
        saved = reopening.CaptureSession() ?? throw new Exception("Renewal produced no persistent session");
        Check(saved.ExpiresAt > older.ExpiresAt.AddDays(1), "Restoring did not capture the server's renewed expiry");
        await Control("shorten", saved.SessionId);
        await reopening.RefreshSessionAsync(cancellation);
        var shortened = reopening.CaptureSession() ?? throw new Exception("Active identity read did not capture the session");
        Check(shortened.ExpiresAt < saved.ExpiresAt.AddHours(-1), "Active identity read ignored server expiry");
        await Control("age", saved.SessionId);
        await reopening.RefreshSessionAsync(cancellation);
        var refreshed = reopening.CaptureSession() ?? throw new Exception("Active renewal produced no persistent session");
        Check(refreshed.ExpiresAt > shortened.ExpiresAt.AddHours(1), "Active renewal did not capture the server's renewed expiry");
        saved = refreshed;
    }
    await Control("expire", otherSaved.SessionId);
    await Reject(() => FinanceClient.RestoreAsync(other.Origin, otherSaved, cancellation), "Restored a server-expired session");

    await Control("block-delete");
    try
    {
        using var cannotRevoke = await FinanceClient.RestoreAsync(client.Origin, saved, cancellation);
        try
        {
            await cannotRevoke.SignOutAsync(cancellation);
            throw new Exception("Sign-out reported success although the original cookie still authenticates");
        }
        catch (FinanceApiException error) when (error.Status == System.Net.HttpStatusCode.Conflict) { }
        await Reject(() => cannotRevoke.AccountsAsync(cancellation), "Unconfirmed sign-out left private data accessible in the client");
        using var stillActive = await FinanceClient.RestoreAsync(client.Origin, saved, cancellation);
        Check((await stillActive.AccountsAsync(cancellation)).Single().Id == account.Id, "Fault did not leave the original cookie valid");
    }
    finally { await Control("allow-delete"); }
}

using var restored = await FinanceClient.RestoreAsync(client.Origin, saved, cancellation);
Check((await restored.AccountsAsync(cancellation)).Single().Id == account.Id, "Restore did not preserve the correct owner");
using var peer = await FinanceClient.RestoreAsync(client.Origin, saved, cancellation);
await peer.SignOutAsync(cancellation);
Check(peer.CaptureSession() is null, "Signed-out client retained a persistent session");
await Reject(() => peer.AccountsAsync(cancellation), "Signed-out client read private data");
await Reject(() => restored.RefreshSessionAsync(cancellation), "An already-open peer passed identity verification after sign-out");
await Reject(() => FinanceClient.RestoreAsync(client.Origin, saved, cancellation), "Foreground restore accepted the pinned envelope after peer sign-out");
Console.WriteLine("Windows Finance HTTPS integration passed: auth, isolation, overview, properties, import, readback, sign-out.");
Console.WriteLine("Remembered Finance session checks passed: identity and origin binding, offline retry, rolling renewal, local/server expiry and revocation.");
