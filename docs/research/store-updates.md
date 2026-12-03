# Microsoft Store updates of the running app

What Windows and the Store do with an update while the packaged app runs, read for the in-app install (`StoreUpdates` in
Presentation, `App.StoreUpdates.cs`, `Services\WindowsStoreUpdates.cs`). None of this has been seen live: a real Store
update needs a Store-installed copy (a listed app or a package flight). The points under "Not documented, so not relied
on" should be replaced with what the first live update logs.

## What Microsoft documents

- The Store closes a running packaged desktop app to install its update: "If your application is open when users
  install an update to it, the application closes", with WM_QUERYENDSESSION, then WM_ENDSESSION (or WM_CLOSE), and "30
  seconds to close its own processes or the platform terminates them forcefully"
  (https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/desktop-to-uwp-extensions, "Restart automatically
  after receiving an update from the Microsoft Store"). The helpers and the server run from the package folder, so they
  are closed too; that is why the app installs only after its own shutdown, and not while any of them still runs.
- A process that called `RegisterApplicationRestart` is started again after the update, "in every process that you want
  to restart" (same page). `RESTART_NO_PATCH` (4) is what turns that off; the app sets only no-crash, no-hang and
  no-reboot. Windows restarts only a process that ran at least 60 seconds
  (https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-registerapplicationrestart), so it registers
  for the whole run, minutes after launch, which also covers an update the Store installs on its own while the app runs.
- `TrySilentDownload...` "will succeed only if the user has enabled the Update apps automatically setting in the Store
  and the user is not on a metered network"
  (https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/package-updates-from-store). Its task "will complete
  after the update packages are downloaded and installed"; nothing says whether the calling process survives that.
- A desktop app's `StoreContext` needs an owner window (`InitializeWithWindow`) "or this object will return inaccurate
  data or errors", even for calls that show nothing (0x80070578, ERROR_INVALID_WINDOW_HANDLE)
  (https://learn.microsoft.com/en-us/windows/uwp/monetize/in-app-purchases-and-trials). The app keeps a hidden window of
  its own for this, since the main window is gone by the time the install runs.
- The Store answers at most one check every 30 minutes and ten a day, returning "the last known status" past that
  (`GetAppAndOptionalStorePackageUpdatesAsync` reference). The schedule asks once a day, six hours after a failure.
- `Mandatory` is set per submission in Partner Center and "not enforced by Microsoft"; it is the app's to act on. The app
  logs it and waits for the same quiet moment.
- A sideloaded package "will not be authenticated by the store" (Microsoft Q&A 1419198), and an app the Store does not
  know gets 0x803F6107. So the test-signed package (`MessageLink-StoreSigned`) cannot exercise any of this; the app
  skips everything unless `Package.SignatureKind` is Store. A package flight is the way to test before the listing is public
  (https://learn.microsoft.com/en-us/windows/apps/publish/package-flights): install a lower version from the flight, then
  publish a higher one to it.

## Not documented, so not relied on

- Whether the Store, updating by itself, closes the app or defers the registration until the package is free
  (`DeferRegistrationWhenPackagesAreInUse`). Field reports disagree, and one on Windows 11 build 26300 says a
  deferred registration needed a sign-out. Either way the app's own install goes through its quit first.
- `CanSilentlyDownloadStorePackageUpdates` was reported (Microsoft Q&A 42692, 2020) to fail natively while offline, so the
  app does not ask it and reads the download's state instead.
- The command line and executable Windows uses for the restart after an update. The app registers the window's state
  (`--background` in the tray, `--restored` with the window showing, `--restored-front` for Restart to update), so an
  update keeps the window's last state. The next launch logs `update result from= to= outcome= launch=` from a
  marker the install leaves (`update.pending` in the data folder); `launch=plain` would mean the restart lost its argument.
- `AppInstance.Restart` (Windows App SDK) restarts at once and is not tied to an update; it ends the process without the
  shutdown (`MainWindow.Sample.cs`), so it is not used.
