using System.ComponentModel;
using System.Net;
using System.Security;
using Finance.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Finance.App;

internal sealed partial class MainWindow
{
    private readonly WindowsSessionVault sessionVault = new();
    private RememberedSession? savedSession;
    private bool sessionBusy, forgetPending;
    private string pendingSignOutStatus = "";
    private DateTimeOffset nextIdentityCheck;
    private const string SaveWarning = "Signed in for this window only. Windows could not save your sign-in.";
    private const string UnconfirmedRevocation = "Server sign-out was not confirmed.";

    private bool foreground, restoreOnActivation;
    private CancellationTokenSource? restoreRequest;

    internal void StartSessionRestore()
    {
        restoreOnActivation = true;
        if (foreground) _ = RestoreSessionAsync();
    }

    private void OnSessionActivation(object sender, WindowActivatedEventArgs args)
    {
        if (closed) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            foreground = false;
            if (restoreRequest is not null)
            {
                restoreOnActivation = true;
                restoreRequest.Cancel();
            }
            if (client is not null && savedSession is not null)
            {
                restoreOnActivation = true;
                if (selectingImportFile && (importResume is null || importResume.Task.IsCompleted))
                    importResume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ResetWorkspace(keepRoute: true)?.Dispose();
                RenderSessionStatus("Checking your saved Finance sign-in…");
            }
            return;
        }
        foreground = true;
        if (restoreOnActivation) DispatcherQueue.TryEnqueue(() =>
        {
            if (restoreOnActivation) _ = RestoreSessionAsync();
        });
    }

    private async Task RestoreSessionAsync()
    {
        if (closed || !foreground || sessionBusy || signingIn || forgetPending || client is not null) return;
        sessionBusy = true;
        restoreOnActivation = false;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        restoreRequest = request;
        RenderSessionStatus("Checking your saved Finance sign-in…");
        FinanceClient? candidate = null;
        try
        {
            var saved = await Task.Run(sessionVault.Load, request.Token);
            if (closed) return;
            if (savedSession is { } expected && saved != expected)
            {
                request.Token.ThrowIfCancellationRequested();
                SavedSessionChanged();
                return;
            }
            // Pin the first record read, even if the window deactivated during the vault read.
            savedSession ??= saved;
            request.Token.ThrowIfCancellationRequested();
            if (saved is null) { ShowSignIn(""); return; }
            if (sessionVault.IsSignedOut(saved))
            {
                ClearSession("Signed out on this PC.", UnconfirmedRevocation);
                return;
            }
            if (!sessionVault.Replace(saved, saved)) { SavedSessionChanged(); return; }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            candidate = await FinanceClient.RestoreAsync(FinanceClient.ParseOrigin(saved.Origin), saved, token);
            token.ThrowIfCancellationRequested();
            if (candidate.CaptureSession() is not { } renewed) throw new FinanceApiException(HttpStatusCode.Unauthorized, "This Finance session has expired.");
            if (!sessionVault.Replace(saved, renewed)) { SavedSessionChanged(); return; }
            savedSession = renewed;
            var restoredPage = page;
            var restoredAccountId = accountId;
            AccountDetail? detail = null;
            if (restoredPage == DetailPage && restoredAccountId is { } id)
            {
                try
                {
                    detail = await candidate.AccountAsync(id, token);
                }
                catch (FinanceApiException error) when (error.Status == HttpStatusCode.NotFound)
                {
                    token.ThrowIfCancellationRequested();
                }
                if (detail is null)
                {
                    restoredPage = AccountsPage;
                    restoredAccountId = null;
                }
            }
            var view = detail is not null ? await BuildAccountAsync(candidate, detail, token)
                : restoredPage == SettingsPage ? null : await BuildPrivatePageAsync(candidate, restoredPage, restoredAccountId, token);
            token.ThrowIfCancellationRequested();
            if (!sessionVault.Replace(renewed, renewed)) { SavedSessionChanged(); return; }
            C<TextBox>("ServerUrl").Text = renewed.Origin;
            C<TextBox>("Username").Text = renewed.Username;
            page = restoredPage;
            accountId = restoredAccountId;
            ShowWorkspace(candidate);
            content.Content = view ?? BuildSettings(candidate);
            candidate = null;
            C<TextBlock>("PageTitle").Text = page;
            if (!modal) C<Button>("Refresh").Focus(FocusState.Programmatic);
        }
        catch (FinanceApiException error) when (error.Status == HttpStatusCode.Unauthorized)
        {
            if (!request.IsCancellationRequested) ClearSession("Your saved sign-in expired or could not be verified. Sign in again.");
        }
        catch (Exception error) when (Expected(error) || VaultError(error))
        {
            if (!request.IsCancellationRequested) RenderSessionStatus(VaultError(error)
                ? "Could not verify your saved sign-in in Windows storage."
                : "Could not open your saved Finance session. Check your connection and try again.", retry: true);
        }
        finally
        {
            candidate?.Dispose();
            restoreRequest = null;
            sessionBusy = false;
            if (!restoreOnActivation || closed) importResume?.TrySetResult(page == DetailPage ? client : null);
            else if (foreground) _ = RestoreSessionAsync();
        }
    }

    private void SavedSessionChanged()
    {
        ResetWorkspace()?.Dispose();
        // Do not remove or adopt the record written by another window.
        savedSession = null;
        ShowSignIn("The saved sign-in changed or was signed out. Sign in to choose an account.");
    }

    private string SaveNewSession(FinanceClient api)
    {
        if (api.Origin.Scheme == Uri.UriSchemeHttp) return "Loopback HTTP sign-in is for this window only.";
        if (api.CaptureSession() is not { } saved) return SaveWarning;
        try
        {
            if (!sessionVault.Save(saved))
                throw new FinanceApiException(HttpStatusCode.Unauthorized, "This session was signed out. Sign in again.");
            savedSession = saved;
            return "";
        }
        catch (Exception error) when (VaultError(error)) { return SaveWarning; }
    }

    private async Task RenewSessionIfDueAsync(FinanceClient api, CancellationTokenSource request)
    {
        if (savedSession is not { } previous || DateTimeOffset.UtcNow < nextIdentityCheck) return;
        await api.RefreshSessionAsync(request.Token);
        request.Token.ThrowIfCancellationRequested();
        if (!OwnsPage(request, api)) return;
        if (api.CaptureSession() is not { } renewed) throw new FinanceApiException(HttpStatusCode.Unauthorized, "This Finance session has expired.");
        try
        {
            if (!sessionVault.Replace(previous, renewed)) { SavedSessionChanged(); return; }
            savedSession = renewed;
        }
        catch (Exception error) when (VaultError(error))
        {
            nextIdentityCheck = DateTimeOffset.UtcNow.AddMinutes(1);
            return;
        }
        nextIdentityCheck = DateTimeOffset.UtcNow.AddHours(1);
    }

    private async Task ForgetSessionAsync(FinanceClient? api)
    {
        if (closed || sessionBusy || signingIn || api != client) return;
        var saved = savedSession;
        if (api is null && saved is null) return; // Never act on an unread credential.
        sessionBusy = true;
        var previous = ResetWorkspace();
        RenderSessionStatus("Signing out on this PC…");
        var removed = TryForgetSession(out var warning);
        if (warning.Length > 0) RenderSessionStatus(warning);
        string remote = UnconfirmedRevocation;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            if (previous is null && saved is { IsUsable: true })
                previous = await FinanceClient.RestoreAsync(FinanceClient.ParseOrigin(saved.Origin), saved, deadline.Token);
            if (previous is not null)
            {
                await previous.SignOutAsync(deadline.Token);
                remote = "";
            }
        }
        catch (Exception error) when (Expected(error)) { /* A failed or ambiguous request is not proof of revocation. */ }
        finally
        {
            previous?.Dispose();
            sessionBusy = false;
            if (!closed) PresentSignOut(removed, warning, "Signed out on this PC.", remote);
        }
    }

    private bool TryForgetSession(out string warning)
    {
        warning = "";
        if (savedSession is { } expected)
        {
            var marked = false;
            try { sessionVault.MarkSignedOut(expected); marked = true; }
            catch (Exception error) when (VaultError(error))
            {
                warning = "Windows could not record sign-out.";
            }

            var removed = false;
            try
            {
                removed = sessionVault.RemoveMatching(expected);
                // A concurrent renewal can change the envelope. Do not delete a stale record;
                // an explicit retry may act on the newly read envelope for the same session only.
                if (!removed && sessionVault.Load() is { } current && WindowsSessionVault.SameSession(current, expected))
                    savedSession = current;
            }
            catch (Exception error) when (VaultError(error)) { }

            if (!removed)
            {
                forgetPending = true;
                warning = marked
                    ? "Windows could not remove the saved sign-in, but Finance will not reopen this session. Retry to remove it."
                    : "Windows could not record sign-out or remove the saved sign-in. It may reopen after restart. Retry before closing Finance.";
                return false;
            }
        }

        savedSession = null;
        forgetPending = false;
        return true;
    }

    private void RetryForgetSession()
    {
        if (closed || sessionBusy || !forgetPending) return;
        var removed = TryForgetSession(out var warning);
        PresentSignOut(removed, warning, "Saved sign-in removed from this PC.", pendingSignOutStatus);
    }

    private void PresentSignOut(bool removed, string warning, string localStatus, string remoteStatus)
    {
        pendingSignOutStatus = removed ? "" : remoteStatus;
        var message = string.Join(" ", new[] { removed ? localStatus : "", warning, remoteStatus }.Where(text => text.Length > 0));
        if (removed) ShowSignIn(message);
        else RenderSessionStatus(message, retry: true);
    }

    private FinanceClient? ResetWorkspace(bool keepRoute = false)
    {
        var previous = client;
        client = null;
        pageRequest?.Cancel();
        pageRequest = null;
        importRequest?.Cancel();
        DetachUpdates();
        content.Content = null;
        C<TextBlock>("PageTitle").Text = "";
        Status("");
        navigation.Visibility = Visibility.Collapsed;
        if (!keepRoute)
        {
            page = OverviewPage;
            accountId = null;
        }
        privateDialog?.Hide();
        return previous;
    }

    private void ShowWorkspace(FinanceClient api)
    {
        client = api;
        nextIdentityCheck = DateTimeOffset.UtcNow.AddHours(1);
        DetachUpdates();
        C<TextBlock>("SignInStatus").Text = "";
        C<Border>("SessionView").Visibility = Visibility.Collapsed;
        C<ScrollViewer>("SignInView").Visibility = Visibility.Collapsed;
        SelectNavigationPage();
        C<Button>("Refresh").IsEnabled = !modal;
        navigation.Visibility = Visibility.Visible;
    }

    private void ShowSignIn(string message)
    {
        C<Border>("SessionView").Visibility = Visibility.Collapsed;
        C<ScrollViewer>("SignInView").Visibility = Visibility.Visible;
        C<TextBlock>("SignInStatus").Text = message;
        if (message.Length > 0) C<PasswordBox>("Password").Focus(FocusState.Programmatic);
        else C<TextBox>("ServerUrl").Focus(FocusState.Programmatic);
        ShowSignedOutUpdates();
    }

    private void RenderSessionStatus(string message, bool retry = false)
    {
        C<ScrollViewer>("SignInView").Visibility = Visibility.Collapsed;
        C<Border>("SessionView").Visibility = Visibility.Visible;
        C<TextBlock>("SessionStatus").Text = message;
        var retryButton = C<Button>("RetrySession");
        retryButton.Content = forgetPending ? "Retry sign-out" : "Try again";
        retryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        C<Button>("ForgetSession").Visibility = retry && !forgetPending && savedSession is not null ? Visibility.Visible : Visibility.Collapsed;
        if (retry) retryButton.Focus(FocusState.Programmatic);
    }

    private static bool VaultError(Exception error) => error is Win32Exception or UnauthorizedAccessException or IOException or SecurityException;
}
