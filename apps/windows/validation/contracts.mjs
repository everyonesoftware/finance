import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { test } from 'node:test';

const source = path => new URL(`../Finance.App/${path}`, import.meta.url);
test('native client declares a WinUI executable and a credential-entry shell', () => {
  assert.ok(existsSync(source('Finance.App.csproj')), 'Finance must have its own native project');
  const project = readFileSync(source('Finance.App.csproj'), 'utf8');
  const shell = readFileSync(source('Shell.xaml'), 'utf8');
  assert.match(project, /<UseWinUI>true<\/UseWinUI>/);
  assert.match(project, /<OutputType>WinExe<\/OutputType>/);
  for (const field of ['ServerUrl', 'Username']) assert.match(shell, new RegExp(`<TextBox[^>]+x:Name="${field}"`));
  assert.match(shell, /<PasswordBox[^>]+x:Name="Password"/);
  assert.doesNotMatch(shell, /WebView|x:Class|x:Bind/);
});

test('Finance shell uses a themed canvas and compact native navigation', () => {
  const shell = readFileSync(source('Shell.xaml'), 'utf8');
  assert.match(shell, /x:Name="ShellCanvas"[^>]+\{ThemeResource FinanceCanvas\}/);
  assert.match(shell, /OpenPaneLength="246"/);
  for (const theme of ['Light', 'Dark', 'HighContrast']) assert.match(shell, new RegExp(`x:Key="${theme}"`));
  assert.match(shell, /x:Name="PageStatus"[^>]+Visibility="Collapsed"/);
});

test('startup begins with neither sign-in nor private navigation visible', () => {
  const shell = readFileSync(source('Shell.xaml'), 'utf8');
  const program = readFileSync(source('Program.cs'), 'utf8');
  for (const view of ['SignInView', 'Navigation']) {
    assert.match(shell, new RegExp(`x:Name="${view}"[^>]+Visibility="Collapsed"`));
  }
  assert.match(shell, /x:Name="SessionView"/);
  assert.match(program, /window\.StartUpdateCheck\(\);\s*window\.StartSessionRestore\(\);/);
});

test('restored navigation stays hidden until server identity and initial data are read', () => {
  const window = readFileSync(source('MainWindow.cs'), 'utf8');
  const session = existsSync(source('MainWindow.Session.cs')) ? readFileSync(source('MainWindow.Session.cs'), 'utf8') : window;
  assert.match(session, /await FinanceClient\.RestoreAsync\([\s\S]+?await BuildPrivatePageAsync\([\s\S]+?token\.ThrowIfCancellationRequested\(\);\s*if \(!sessionVault\.Replace\(renewed, renewed\)\) \{ SavedSessionChanged\(\); return; \}[\s\S]+?ShowWorkspace\(/);
});

test('sign-out records durable intent before removing the exact credential or contacting the server', () => {
  const session = readFileSync(source('MainWindow.Session.cs'), 'utf8');
  const vault = readFileSync(source('WindowsSessionVault.cs'), 'utf8');
  assert.match(session, /ResetWorkspace\(\)[\s\S]+?TryForgetSession\([\s\S]+?await previous\.SignOutAsync\(/);
  assert.match(session, /sessionVault\.MarkSignedOut\(expected\)[\s\S]+?sessionVault\.RemoveMatching\(expected\)/);
  assert.match(vault, /RemoveMatching\(RememberedSession expected\)[\s\S]+?current == expected/);
  assert.doesNotMatch(session, /sessionVault\.Clear\(|clearUnknownEntry|forgetAll/);
  assert.match(session, /Windows could not record sign-out/);
});

test('retry cannot adopt a replacement vault record after the original candidate is pinned', () => {
  const window = readFileSync(source('MainWindow.cs'), 'utf8');
  const session = readFileSync(source('MainWindow.Session.cs'), 'utf8');
  const restore = session.slice(session.indexOf('private async Task RestoreSessionAsync'), session.indexOf('private void SavedSessionChanged'));
  assert.doesNotMatch(restore, /savedSession = null;/);
  assert.match(restore, /savedSession is \{ \} expected && saved != expected[\s\S]*?SavedSessionChanged\(\);\s*return;\s*\}\s*[^\n]*\n\s*savedSession \?\?= saved;[\s\S]*?RestoreAsync\(/);
  assert.match(session, /private void SavedSessionChanged\(\)[\s\S]*?savedSession = null;\s*ShowSignIn\(/);
  assert.match(restore, /if \(!sessionVault\.Replace\(saved, renewed\)\) \{ SavedSessionChanged\(\); return; \}\s*savedSession = renewed;/);
  assert.match(window, /RetrySession"\)\.Click[\s\S]*?SessionView"\)\.Visibility != Visibility\.Visible[\s\S]*?return;[\s\S]*?await RestoreSessionAsync\(/);
});

test('a remembered workspace is hidden and its reads retired before foreground restore', () => {
  const window = readFileSync(source('MainWindow.cs'), 'utf8');
  const session = readFileSync(source('MainWindow.Session.cs'), 'utf8');
  assert.match(window, /Activated \+=.*OnSessionActivation/);
  assert.match(session, /WindowActivationState\.Deactivated[\s\S]*?ResetWorkspace\([\s\S]*?RestoreSessionAsync\(/);
  assert.match(session, /ResetWorkspace\([^)]*\)\s*\{[\s\S]*?client = null;[\s\S]*?pageRequest\?\.Cancel\(\);[\s\S]*?content\.Content = null;[\s\S]*?navigation\.Visibility = Visibility\.Collapsed/);
  assert.match(session, /restoreOnActivation = true;\s*restoreRequest\.Cancel\(\);/);
  assert.match(session, /if \(closed \|\| !foreground \|\| sessionBusy \|\| signingIn/);
  assert.match(window, /if \(signingIn \|\| sessionBusy \|\| closed \|\| !foreground/);
});

test('foreground restore returns to Accounts only when the retained account detail no longer exists', () => {
  const session = readFileSync(source('MainWindow.Session.cs'), 'utf8');
  const restore = session.slice(session.indexOf('private async Task RestoreSessionAsync'), session.indexOf('private void SavedSessionChanged'));
  assert.match(restore, /savedSession = renewed;[\s\S]*?if \(restoredPage == DetailPage && restoredAccountId is \{ \} id\)[\s\S]*?try\s*\{\s*detail = await candidate\.AccountAsync\(id, token\);\s*\}\s*catch \(FinanceApiException error\) when \(error\.Status == HttpStatusCode\.NotFound\)/,
    'only a 404 from the account detail request after identity verification can trigger the fallback');
  assert.match(restore, /if \(detail is null\)\s*\{\s*restoredPage = AccountsPage;\s*restoredAccountId = null;\s*\}[\s\S]*?await BuildPrivatePageAsync\(candidate, restoredPage, restoredAccountId, token\)/,
    'restore loads the accounts list rather than retrying the deleted detail');
  assert.match(restore, /token\.ThrowIfCancellationRequested\(\);\s*if \(!sessionVault\.Replace\(renewed, renewed\)\) \{ SavedSessionChanged\(\); return; \}[\s\S]*?page = restoredPage;\s*accountId = restoredAccountId;\s*ShowWorkspace\(candidate\);/,
    'the fallback route is published only after cancellation and exact credential checks');
  assert.match(restore, /importResume\?\.TrySetResult\(page == DetailPage \? client : null\);/,
    'a pending import gets no client after falling back to the accounts list');
  const importSource = readFileSync(source('MainWindow.Import.cs'), 'utf8');
  assert.match(importSource, /bool OwnsImport\(\) => !closed && ReferenceEquals\(api, client\) && page == DetailPage && accountId == account\.Id;/);
  assert.match(importSource, /await resume\.Task\.WaitAsync\(lifetimeToken\)[\s\S]*?if \(!OwnsImport\(\)\) return;[\s\S]*?await ReadImportFileAsync\(/,
    'a resumed picker must still own the same account before it reads the selected file');
});

test('startup and renewal honor the durable sign-out intent without hiding an unrelated session', () => {
  const session = readFileSync(source('MainWindow.Session.cs'), 'utf8');
  const vault = readFileSync(source('WindowsSessionVault.cs'), 'utf8');
  assert.match(session, /sessionVault\.IsSignedOut\(saved\)[\s\S]+?return;[\s\S]+?await FinanceClient\.RestoreAsync\(/);
  assert.match(vault, /Replace\(RememberedSession expected, RememberedSession replacement\)[\s\S]+?IsMarked\(expected\)/);
  assert.match(vault, /Registry\.CurrentUser/);
  assert.match(vault, /key\.SetValue\(IntentName\(session\)[\s\S]+?RegFlushKey\(key\.Handle\)/);
  assert.match(session, /!forgetPending && savedSession is not null/);
});

test('One shared native update panel serves both window routes and is disposed on close', () => {
  const project = readFileSync(source('Finance.App.csproj'), 'utf8');
  const pages = readFileSync(source('MainWindow.Pages.cs'), 'utf8');
  const window = readFileSync(source('MainWindow.cs'), 'utf8');
  const program = readFileSync(source('Program.cs'), 'utf8');
  assert.match(project, /Include="EveryoneSoftware.WindowsCommon" Version="\[0\.1\.15\]"/);
  assert.match(program, /SetAutoApplyOnStartup\(false\)/);
  assert.match(program, /window\.Activate\(\);\s*window\.StartUpdateCheck\(\);/);
  assert.match(window, /InitializeUpdates\(\)/);
  assert.match(window, /closed = true;\s*DisposeUpdates\(\);/);
  const session = readFileSync(source('MainWindow.Session.cs'), 'utf8');
  assert.match(session, /private void ShowSignIn\([\s\S]+?ShowSignedOutUpdates\(\)/);
  assert.match(pages, /panel\.Children\.Add\(BuildSettingsUpdates\(\)\)/);
  const updates = readFileSync(source('MainWindow.Updates.cs'), 'utf8');
  assert.equal([...updates.matchAll(/new WindowsUpdatesPanel\(/g)].length, 1);
  for (const action of ['Check', 'Download', 'Restart']) {
    assert.match(updates, new RegExp(`\\.${action}Requested\\s*\\+=`));
    assert.match(updates, new RegExp(`\\.${action}Requested\\s*-=`));
  }
  assert.match(updates, /DispatcherQueue|dispatcher\.TryEnqueue/);
});

test('The shared update card uses Finance badge colors for the current normal theme', () => {
  const updates = readFileSync(source('MainWindow.Updates.cs'), 'utf8');
  assert.match(updates, /root\.Loaded \+= ApplyUpdateBadgeColors;/);
  assert.match(updates, /root\.ActualThemeChanged \+= ApplyUpdateBadgeColors;/);
  assert.match(updates, /root\.Loaded -= ApplyUpdateBadgeColors;/);
  assert.match(updates, /root\.ActualThemeChanged -= ApplyUpdateBadgeColors;/);
  assert.match(updates, /root\.Resources\.ThemeDictionaries\[root\.ActualTheme == ElementTheme\.Dark \? "Dark" : "Light"\]/);
  assert.match(updates, /updatesPanel\.SetBadgeColors\(\s*\(\(SolidColorBrush\)palette\["NavigationViewItemBackgroundSelected"\]\)\.Color,\s*\(\(SolidColorBrush\)palette\["FinanceGreen"\]\)\.Color\);/);
  assert.match(updates, /private UIElement BuildSettingsUpdates\(\)\s*\{[^}]*return host;/,
    'the shared panel already renders its own card');
});

test('Dashboard shares structured ledger rows with the bounded transaction list', () => {
  const shell = readFileSync(source('Shell.xaml'), 'utf8');
  const pages = readFileSync(source('MainWindow.Pages.cs'), 'utf8');
  for (const field of ['Description', 'Details', 'Amount']) assert.match(shell, new RegExp(`Text="\\{Binding ${field}\\}"`));
  assert.match(pages, /BuildNetWorthChart\(points\)/);
  assert.match(pages, /ResponsivePair\(recentCard, accountsCard/);
  assert.match(pages, /WithHeader\(header, list\)/);
  assert.doesNotMatch(pages, /Scroll\(list\)/);
});
