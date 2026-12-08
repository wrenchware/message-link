using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;

namespace MessageLink.Server.Network;

// Add an assistant in one command (docs/PROVIDERS.md, Hermes):
// the page asks what Hermes runs on and for the password, then shows one command to run where Hermes runs, as reports'
// setup does (ServerPage.ReportSetup.cs). Its installer lists the Hermes profiles there that aren't assistants yet and
// adds the one left, or the ones the person picks; each gets an API key when it has none (a key it has is kept, so other
// clients of the profile keep working), checked with Hermes, and sent with the one-time code over the connection pinned
// to this server. The server adds them once Hermes takes every key at an address the server reaches, then their reports
// are turned on in the same run. The key never shows on a page or in a command line, and the profile's name is never
// typed here: the command sees the real ones. Typing the address and key stays, as "Set up manually instead" (/hermes).
internal sealed partial class ServerPage
{
    internal const string AddPath = "/hermes/add", AddWatchPath = "/hermes/add/setup";

    private static IEnumerable<Route> AddRoutes => [.. new[] { AddPath, AddWatchPath }.Select(path =>
        new Route(path, Verbs.Both, (page, call) => page.AddAssistantAsync(call.Context, call.Path, call.Form, call.Token)) { Body = MaxHermesForm, Present = HasHermesReports, Place = AssistantsPlace })];

    private async Task AddAssistantAsync(HttpContext context, string path, IFormCollection? form, string token)
    {
        var reports = Reports!;
        if (path == AddWatchPath)
        {
            await AddWatchAsync(context).ConfigureAwait(false);
            return;
        }
        const string title = "Add an assistant";
        string Ask(string? problem) => AddForm(context, token, problem, form?["where"], form?["system"]);
        if (form is null)
        {
            await PageAsync(context, StatusCodes.Status200OK, title, Ask(null)).ConfigureAwait(false);
            return;
        }
        if (SystemOf(form["system"]) is not { } system)
        {
            await PageAsync(context, StatusCodes.Status400BadRequest, title, Ask(ChooseSystem)).ConfigureAwait(false);
            return;
        }
        if (!await PasswordAgainAsync(context, form, "hermes_add", title, Ask).ConfigureAwait(false)) return;
        if (AnswerOf(form, system) is not { } answer)
        {
            await PageAsync(context, StatusCodes.Status400BadRequest, title, Ask(TailnetFirst)).ConfigureAwait(false);
            return;
        }
        AgentSetupIssue issued;
        try { issued = reports.IssueAddCode(); }
        catch (ArgumentException refused)
        {
            // The backend's own sentences, written for a person.
            await PageAsync(context, StatusCodes.Status400BadRequest, title, Ask(refused.Message)).ConfigureAwait(false);
            return;
        }
        // Hermes reaches this server from where any other assistant's reports do, when one has them on: they all run in
        // the one Hermes.
        var kept = reports.ReportsState.Select(r => r.Address).FirstOrDefault(a => a is { Length: > 0 });
        var (command, where) = SetupCommand(context.Request, issued.Code, null, kept, answer);
        log("server page hermes outcome=add_shown");
        context.Response.Headers.CacheControl = "no-store";
        await PageAsync(context, StatusCodes.Status200OK, title, AddBody(command, where, issued.Id)).ConfigureAwait(false);
    }

    private string AddForm(HttpContext context, string token, string? problem, string? where, string? system) =>
        AskBody(context, "hermes_add", AddPath, token, "Chat with your Hermes profiles in Message Link. You run one command where Hermes runs, choose the profiles to add, "
            + "and each gets its own conversation.", "Show the command", problem, before: SetupFields(where, system))
            .Replace("</section>", "<p><a href=\"/hermes\">Set up manually instead</a></p></section>", StringComparison.Ordinal);

    private string AddBody(string command, string where, string id)
    {
        return new StringBuilder("<section>").Append(Para(where))
            .Append("<div id=\"setup-command\"><p class=\"copy block line\">").Append(Html(command)).Append("</p>")
            .Append("<p><button type=\"button\" class=\"quiet small\" data-copy-code=\"").Append(Html(command)).Append("\">Copy</button></p>")
            .Append(Para("It works once, within " + (int)AgentReportRules.SetupLifetime.TotalMinutes + " minutes. It lists the Hermes profiles on that computer that "
                + "aren't in Message Link yet and adds the ones you choose. Each gets an API key if it doesn't have one, connects to this server and can message you "
                + "first. Hermes restarts at the end."))
            .Append("</div>")
            .Append("<div class=\"box\" id=\"setup\" data-watch=\"").Append(Html(AddWatchPath + "?id=" + Uri.EscapeDataString(id))).Append("\">")
            .Append(Row("Waiting for the command", "This page shows the result when the command is done.", null, null, id: "setup-state"))
            .Append("</div>")
            .Append("<p><a href=\"/hermes\">Set up manually instead</a></p>")
            .Append("<p><a href=\"/manage/hermes\">Done</a></p></section>")
            .Append("<script>").Append(SetupScript).Append("</script>").ToString();
    }

    // An add code's state as JSON for SetupScript: never the code or a key. Done carries its own words, since the
    // assistants are new.
    private async Task AddWatchAsync(HttpContext context)
    {
        var id = context.Request.Query["id"].ToString();
        var response = context.Response;
        if (Reports!.SetupState(id) is not { } state)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var agents = Hermes!.State.Agents;
        string NameOf(string profile) => agents.FirstOrDefault(a => a.Name == profile) is { } agent ? HermesNames(agent).Name : HermesBackend.DefaultTitle(profile);
        var names = (state.Profiles ?? []).Select(NameOf).ToArray();
        object answer = state.Phase switch
        {
            AgentSetupPhase.Waiting => new { state = "waiting", problem = AddProblem(state, state.Profile is { } profile ? NameOf(profile) : null) },
            AgentSetupPhase.Done => new
            {
                state = "done", title = "Added",
                under = Together(names) + (names.Length == 1 ? " is" : " are") + " ready in Message Link and can message you first."
                    + (HermesClient.ParseBase(state.Hermes) is { } hermes ? " This server reaches Hermes at " + hermes.Authority + "." : ""),
            },
            AgentSetupPhase.Replaced => new { state = "replaced" },
            _ => new { state = "expired" },
        };
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json; charset=utf-8";
        await response.WriteAsync(JsonSerializer.Serialize(answer), Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
    }

    // "A", "A and B", "A, B and C".
    private static string Together(IReadOnlyList<string> names) =>
        names.Count <= 1 ? names.FirstOrDefault() ?? "" : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    // Why the command's last run didn't add its profiles, when it ran; the command itself says what to change.
    private static string? AddProblem(AgentSetupState state, string? name)
    {
        var tried = state.Tried is { Count: > 0 } list ? string.Join(", ", list) : "its address";
        var whose = name is null ? "a profile's" : name + "'s";
        return state.Problem switch
        {
            "unreachable" => "The command ran, but this server couldn't reach Hermes at " + tried + ". Do what the command says, then run it again.",
            "key_rejected" => "The command ran, but Hermes didn't accept " + whose + " API key yet. Do what the command says, then run it again.",
            "no_profile" => "The command ran, but Hermes at " + tried + " doesn't serve " + (name ?? "a profile it chose") + " yet. Do what the command says, then run it again.",
            "saved_unreachable" => "The command ran, but this server couldn't reach Hermes at " + tried + ", where it reaches your other assistants. If Hermes moved, change where it runs with Change assistants, then run the command again.",
            "error" => "The command ran, but Hermes at " + tried + " answered with an error. Run the command again in a minute.",
            "already_added" => "The command ran, but " + (name ?? "a profile it chose") + " is already an assistant here. Run the command again and choose another profile.",
            "too_many" => "The command ran, but Message Link can have up to " + HermesBackend.MaxProfiles + " assistants. Run the command again and choose fewer profiles.",
            _ => null,
        };
    }
}
