using System.Text;
using Microsoft.AspNetCore.Http;
using MessageLink.Protocol;

namespace MessageLink.Server.Network;

// Add a PC, in setup and from the Overview alike, so the two can't drift apart: the PC asks to join with this server's
// address, and is approved in the page's own request box (JoinAsk), the one place that approves. The join line is the
// fallback, folded under the steps, made only with the password (PasswordAgain.Pair, every time).
internal sealed partial class ServerPage
{
    private const string PcTitle = "Add a PC";

    private async Task PairAsync(Call call)
    {
        var (context, token) = (call.Context, call.Token);
        if (DesktopJoinUnavailable)
        {
            await PageAsync(context, StatusCodes.Status200OK, PcTitle, "<section>" + DesktopJoinHelp + "</section>").ConfigureAwait(false);
            return;
        }
        var fromSetup = FromSetup(call.Request, call.Form);
        if (!call.Post)
        {
            await PageAsync(context, StatusCodes.Status200OK, PcTitle, PcPage(context, token, fromSetup)).ConfigureAwait(false);
            return;
        }
        if (!await PasswordAgainAsync(context, call.Form!, PasswordAgain.Pair, PcTitle, problem => PcPage(context, token, fromSetup, problem: problem)).ConfigureAwait(false)) return;
        var code = pairing.Issue();
        await PageAsync(context, StatusCodes.Status200OK, PcTitle, PcPage(context, token, fromSetup, code: code)).ConfigureAwait(false);
    }

    // The screen with its way on: setup's own steps (Next once a line was shown), or back to the Overview.
    private string PcPage(HttpContext context, string token, bool fromSetup, string? code = null, string? problem = null)
    {
        if (!fromSetup) return PcScreen(context, token, false, code, problem) + "<p><a href=\"/\">Back to Overview</a></p>";
        var progress = Progress();
        var body = new StringBuilder();
        StepNumber(body, progress, "pc");
        body.Append(PcScreen(context, token, true, code, problem));
        StepNav(body, "pc", progress, progress.DoneInWalkthrough("pc") || code is not null, token);
        return body.ToString();
    }

    // `code`: a line was just made, shown in place of the password; `problem`: why the password was refused.
    private string PcScreen(HttpContext context, string token, bool fromSetup, string? code = null, string? problem = null)
    {
        var address = PairAddress(context.Request);
        // On the Windows server the page is read on the PC that is the server, where "the PC" would mean this one.
        var pc = DesktopTrust ? "the other PC" : "the PC";
        var body = new StringBuilder("<section class=\"sec pc\"><h2>").Append(PcTitle).Append("</h2>")
            .Append(Para((DesktopTrust ? "Message Link on another Windows PC" : "Message Link on a Windows PC") + " asks this server to join, and you approve it here."))
            .Append("<div class=\"box\"><ol class=\"pc\">");
        PcStep(body, 1, "Install Message Link on " + pc,
            "<a href=\"" + JoinLink.Downloads + "\" target=\"_blank\" rel=\"noopener noreferrer\">Get Message Link for Windows</a>");
        // The words of Message Link for Windows: its welcome's choice, its settings, and its join screen's button.
        PcStep(body, 2, "Connect from " + pc,
            "<span class=\"quiet\">On " + pc + ", choose <strong>Connect to a Message Link Server</strong>, or open "
            + "<span class=\"path\"><b>Settings</b><i>›</i><b>Connections</b><i>›</i><b>Message Link Server</b></span>, and enter this address:</span>"
            + CopyBox(address, "")
            // The address is this server's Tailscale name: the other PC reaches it through Message Link's own
            // Tailscale, with no Tailscale app of its own.
            + "<span class=\"quiet\">" + Html(DesktopTrust
                ? "Message Link on the other PC signs in to Tailscale itself. Choose Sign in to Tailscale on the same screen, with the same Tailscale account as this server, then choose Connect."
                : "Then choose Connect.") + "</span>");
        PcStep(body, 3, "Approve it here",
            "<span class=\"quiet\">" + Html(char.ToUpperInvariant(pc[0]) + pc[1..] + "'s request shows on this page with a code. Approve it if the code matches the one on " + pc + ", then type the finish code it gives you into " + pc + ".") + "</span>");
        body.Append("</ol></div>");

        // The fallback: the three in one line, which the PC's server screen takes pasted into Address.
        body.Append("<details class=\"fallback\"").Append(code is not null || problem is not null ? " open" : "").Append("><summary>Use a join line instead</summary>");
        if (code is not null)
        {
            body.Append(CopyBox(JoinLink.Line(address, fingerprint(), code), " line"))
                .Append("<p class=\"quiet\">It works once, for the next ").Append((int)PairingCodes.Lifetime.TotalMinutes).Append(" minutes. Making another replaces it.</p>")
                .Append(Para("Paste it into Address on " + pc + "."))
                .Append(Para("Check that the fingerprint it shows is this one:"))
                .Append("<p class=\"copy block\">").Append(Html(fingerprint())).Append("</p>")
                .Append("<details><summary>Enter it by hand instead</summary><dl>");
            Row(body, "Pairing code", code, copy: true, large: true);
            Row(body, "Address", address, copy: true);
            Row(body, "Fingerprint", fingerprint(), copy: true);
            body.Append("</dl></details>");
        }
        else
        {
            if (problem is not null) body.Append(Notice(problem));
            else if (AsksPassword(context, PasswordAgain.Pair)) body.Append(Para("Enter your server password."));
            body.Append(PasswordForm(context, PasswordAgain.Pair, "/pair", token, "Show the line", before: fromSetup ? FromSetupField : "", folded: true, refused: problem is not null));
        }
        return body.Append("</details></section>").ToString();
    }

    private static void PcStep(StringBuilder body, int number, string title, string html) =>
        body.Append("<li><span class=\"num\">").Append(number).Append("</span><span class=\"grow\"><strong>").Append(Html(title)).Append("</strong>").Append(html).Append("</span></li>");

    // Text to copy whole, with a Copy button (the page's script, JoinScript, does the copying).
    private static string CopyBox(string text, string kind) =>
        "<div class=\"copybox" + kind + "\"><span class=\"copy\">" + Html(text) + "</span><button type=\"button\" class=\"quiet small\" data-copy-code=\"" + Html(text) + "\">Copy</button></div>";

    private const string PcStyle =
        "section.sec.pc>h2:first-child{font-size:20px;margin:0 2px 12px}section.sec.pc>h2+p{color:var(--soft);margin:0 2px 16px}"
        + "ol.pc{list-style:none;margin:0;padding:0}ol.pc>li{display:flex;gap:14px;padding:14px 16px}ol.pc>li+li{border-top:1px solid var(--hair)}ol.pc .grow{gap:4px}"
        + "ol.pc .num{flex:none;width:24px;height:24px;border-radius:50%;background:var(--field);border:1px solid var(--fieldline);color:var(--soft);font-size:12.5px;font-weight:600;display:flex;align-items:center;justify-content:center}"
        + ".path b{font-weight:600;color:var(--fg)}.path i{font-style:normal;color:var(--faint);margin:0 6px}"
        + ".copybox{display:flex;align-items:center;gap:10px;max-width:100%;padding:6px 6px 6px 12px;margin:4px 0 2px;border:1px solid var(--fieldline);border-radius:8px;background:var(--inset)}ol.pc .copybox{align-self:flex-start}"
        + ".copybox .copy{flex:1;min-width:0;font-size:13px;overflow-wrap:anywhere;color:var(--fg)}.copybox button{flex:none;padding:3px 10px;font-size:12.5px}.copybox.line{margin:4px 0 10px}"
        + "details.fallback{margin:14px 2px 0}details.fallback>summary{color:var(--soft);font-size:13px}details.fallback>summary:hover{color:var(--fg)}details.fallback[open]>summary{margin:0 0 12px}"
        + "details.fallback .copy.block{margin:0 0 12px}details.fallback details>summary{color:var(--soft);font-size:13px}details.fallback details[open]>summary{margin:0 0 10px}details.fallback form{margin:0}";
}
