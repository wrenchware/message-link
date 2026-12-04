using MessageLink.WindowsPlatform;

var protector = new WindowsStateProtector();
var plain = System.Text.Encoding.UTF8.GetBytes("synthetic private state");
var encrypted = await protector.ProtectAsync(plain);
var restored = await protector.UnprotectAsync(encrypted);
if (!plain.SequenceEqual(restored) || plain.SequenceEqual(encrypted)) throw new Exception("Windows user protection round-trip failed");
Console.WriteLine("PASS Windows user protection round-trip with synthetic data");
await ClipboardPhotoCheck.RunAsync();
await NotificationStoreCheck.RunAsync();
InstallHelpersCheck.Run();
return 0;
