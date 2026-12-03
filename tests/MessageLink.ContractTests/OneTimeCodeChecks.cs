using MessageLink.Presentation.Services;

// Copy code: which synthetic texts offer a one-time code, and which do not. Every sample is made up; none is a real
// message.
internal static class OneTimeCodeChecks
{
    public static Task RunAsync()
    {
        (string Text, string Code)[] offered =
        [
            ("Your code is 123456", "123456"),
            ("G-482913 is your Google verification code", "482913"),
            ("G-482913 is your Google verification code.", "482913"),
            ("123-456 is your login code", "123456"),
            ("PIN: 4821", "4821"),
            ("Use 9921 to sign in", "9921"),
            ("Your verification code is 739201. It expires in 10 minutes.", "739201"),
            ("Your Instagram code: 552 918", "552918"),
            ("Enter 88421 to verify your account", "88421"),
            ("Your one-time passcode is 44102938", "44102938"),
            ("OTP 5521 for your transaction", "5521"),
            ("2FA code: 991823", "991823"),
            ("Your security code is 7731. Don't share it.", "7731"),
            ("Sign-in code 604317", "604317"),
            ("<p>Your code is <b>318204</b></p>", "318204"),
            ("Login code 2019", "2019"),
            ("Order 20260924: verify pickup with code 4821", "4821"),
            ("Your authentication code is 000123", "000123"),
            ("Here is your one time code 12345678", "12345678"),
            ("Your code is 4821, valid for 5 minutes", "4821"),
            ("Log in with 305 117 on the new device", "305117"),
        ];
        string?[] passedOver =
        [
            null, "", "   ",
            "Call me at 555-123-4567 about the code",
            "Your login code: 555-123-4567",
            "Your login number is 5551234567",
            "Verify with +1 (555) 123-4567",
            "$1234 verification fee is due",
            "This code is worth 4000€",
            "Code review meet at 12:30",
            "Meet at 1230 pm to talk about the code",
            "Your order 20260924 has shipped",
            "See you in room 482913",
            "Use code 1234 or code 5678",
            "promo code SAVE20",
            "Your 2024 login summary is ready",
            "Verify at https://example.com/v/123456",
            "Login from 192.168.1.10",
            "Code expires 2026-09-24",
            "Your code is ABC4821",
            "Your code is 12",
            "The verification took 3.5 hours",
            "Version 1.2.3456 code",
            "Your verification code is 1234567890123",
        ];
        for (var i = 0; i < offered.Length; i++) Check(OneTimeCode.Find(offered[i].Text) == offered[i].Code, i);
        Console.WriteLine($"PASS A one-time code is found beside a word that says so, as digits only ({offered.Length} samples)");
        for (var i = 0; i < passedOver.Length; i++) Check(OneTimeCode.Find(passedOver[i]) is null, i);
        Console.WriteLine($"PASS Phone numbers, amounts, times, dates, years, links and ties offer no code ({passedOver.Length} samples)");
        return Task.CompletedTask;
    }

    private static void Check(bool value, int sample)
    { if (!value) throw new Exception($"One-time code assertion failed on sample {sample}"); }
}
