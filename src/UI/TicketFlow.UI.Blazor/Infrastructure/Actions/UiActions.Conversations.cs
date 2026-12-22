using Microsoft.AspNetCore.Http;
using TicketFlow.Assist;
using TicketFlow.Automation;
using TicketFlow.Channels;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.UI.Blazor.Pages;
using TicketFlow.Workspaces;

namespace TicketFlow.UI.Blazor.Infrastructure;

public static partial class UiActions
{
    private static void RegisterConversations(Dictionary<string, UiActionHandler> handlers)
    {
        handlers["conversation.send"] = SendAsync;
        handlers["conversation.assign"] = context => CommandAsync(context, "Assignee updated", (service, id, revision) =>
            service.AssignAsync(context.Actor, id, context.Text("assignee") is { } user ? new UserId(user) : null, revision, context.Aborted));
        handlers["conversation.team"] = context => CommandAsync(context, "Team updated", (service, id, revision) =>
            service.SetTeamAsync(context.Actor, id, context.Text("team") is { } team ? new TeamId(team) : null, revision, context.Aborted));
        handlers["conversation.priority"] = context => CommandAsync(context, "Priority updated", (service, id, revision) =>
            service.SetPriorityAsync(context.Actor, id, Enum.Parse<ConversationPriority>(context.Require("priority", "Priority"), ignoreCase: true), revision, context.Aborted));
        handlers["conversation.status"] = context => CommandAsync(context, "Status updated", (service, id, revision) =>
            service.ChangeStatusAsync(context.Actor, id, Status(context.Require("status", "Status")), revision, context.Aborted));
        handlers["conversation.labels.add"] = context => CommandAsync(context, "Label added", (service, id, revision) =>
            service.UpdateLabelsAsync(context.Actor, id, [new LabelId(context.Require("label", "Label").ToLowerInvariant().Replace(' ', '-'))], [], revision, context.Aborted));
        handlers["conversation.labels.remove"] = context => CommandAsync(context, "Label removed", (service, id, revision) =>
            service.UpdateLabelsAsync(context.Actor, id, [], [new LabelId(context.Require("label", "Label"))], revision, context.Aborted));
        handlers["conversation.split"] = SplitAsync;
        handlers["conversation.macro"] = MacroAsync;
        handlers["conversation.canned"] = CannedAsync;
        handlers["conversation.assist.draft"] = DraftAsync;
        handlers["conversation.assist.summary"] = SummaryAsync;
    }

    private static ConversationId ConversationFromPath(UiActionContext context)
    {
        var segments = context.Session.Path.Split('/');
        return segments is ["conversations", var id] ? new ConversationId(Uri.UnescapeDataString(id)) : throw new UiInputException("The conversation is missing.");
    }

    private static async Task<UiActionResult> CommandAsync(UiActionContext context, string success,
        Func<IConversationService, ConversationId, long?, Task<ConversationCommandResult>> command)
    {
        if (context.Session.Service<IConversationService>() is not { } service)
            return UiOutcome.NotFound();
        // Every state-changing command is fenced on the revision the agent saw.
        return UiOutcomes.From(await command(service, ConversationFromPath(context), context.RequireRevision()), success);
    }

    private static async Task<UiActionResult> SplitAsync(UiActionContext context)
    {
        if (context.Session.Service<IConversationSplitService>() is not { } service)
            return UiOutcome.NotFound();
        return await service.SplitAsync(context.Actor, ConversationFromPath(context), new SplitConversationRequest(context.Require("request", "Request"),
            InboxCarryOver.Assignee | InboxCarryOver.Team), context.Aborted) switch
        {
            ConversationSplit split => UiOutcome.Success("New conversation started", $"conversations/{Uri.EscapeDataString(split.Created.Value)}"),
            ConversationNotFound => UiOutcome.NotFound(),
            ConversationRefused refused => UiOutcomes.From((ConversationCommandResult)refused, ""),
        };
    }

    private static ConversationStatus Status(string value) => value switch
    {
        "open" => ConversationStatus.Open,
        "pending" => ConversationStatus.Pending,
        "resolved" => ConversationStatus.Resolved,
        "closed" => ConversationStatus.Closed,
        "snooze-1h" => ConversationStatus.Snoozed(TimeProvider.System.GetUtcNow().AddHours(1)),
        "snooze-tomorrow" => ConversationStatus.Snoozed(new DateTimeOffset(TimeProvider.System.GetUtcNow().UtcDateTime.Date.AddDays(1).AddHours(9), TimeSpan.Zero)),
        _ => throw new UiInputException("Choose a valid status."),
    };

    /// <summary>Reply or private note (fenced on the revision the agent saw), optionally resolving afterwards.</summary>
    private static async Task<UiActionResult> SendAsync(UiActionContext context)
    {
        if (context.Session.Service<IConversationService>() is not { } service)
            return UiOutcome.NotFound();
        var files = context.Form.Files.Where(file => file.Length > 0 || file.FileName.Length > 0).ToList();
        var body = context.Raw("body")?.Trim() ?? "";
        if (body.Length == 0 && files.Count == 0)
            throw new UiInputException("Write a message before sending.");
        var id = ConversationFromPath(context);
        var note = string.Equals(context.Text("kind"), "note", StringComparison.Ordinal);
        if (note && files.Count > 0)
            throw new UiInputException("Files go to the customer. Attach them to a reply, not to a private note.");
        var revision = context.RequireRevision();
        var replies = context.Session.Service<IChannelReplyService>();
        IReadOnlyList<AttachmentRef>? attachments = null;
        if (files.Count > 0)
        {
            (attachments, var refusal) = await StoreFilesAsync(context, replies, id, body.Length, revision, files);
            if (refusal is not null)
                return refusal;
        }
        var result = note
            ? await service.AddNoteAsync(context.Actor, id, new NoteDraft(body), revision, context.Aborted)
            : replies is not null
                ? (await replies.ReplyAsync(context.Actor, id, new OutgoingMessageDraft(body, Attachments: attachments), revision, context.Aborted)).ToCommandResult()
                : await service.ReplyAsync(context.Actor, id, new OutgoingMessageDraft(body), revision, context.Aborted);
        var outcome = UiOutcomes.From(result, note ? "Note added" : "Reply sent");
        if (result.Value is ConversationApplied applied && context.Flag("resolve"))
            outcome = UiOutcomes.From(await service.ChangeStatusAsync(context.Actor, id, ConversationStatus.Resolved, applied.Revision, context.Aborted),
                note ? "Note added and conversation resolved" : "Reply sent and conversation resolved");
        return outcome;
    }

    /// <summary>Hands the files to the application's store, but only once the reply passed the checks that sending repeats.</summary>
    private static async Task<(IReadOnlyList<AttachmentRef>? Attachments, UiOutcome? Refusal)> StoreFilesAsync(UiActionContext context, IChannelReplyService? replies, ConversationId id,
        int bodyLength, long revision, List<IFormFile> files)
    {
        if (replies is null || context.Session.Service<IReplyAttachmentStore>() is not { } store)
            throw new UiInputException("Files cannot be attached here.");
        if (files.Count > ConversationMessageLimits.MaximumAttachments)
            throw new UiInputException($"Attach at most {ConversationMessageLimits.MaximumAttachments} files.");
        if (files.Any(file => file.Length == 0))
            throw new UiInputException("One of the files is empty.");
        if (files.Any(file => file.Length > store.MaximumBytes))
            throw new UiInputException($"Files may be at most {store.MaximumBytes / (1024d * 1024d):0.#} MB.");
        if (await replies.CheckReplyAsync(context.Actor, id, bodyLength, files.Count, revision, context.Aborted) is { } refusal)
            return (null, UiOutcomes.From(refusal.ToCommandResult(), ""));
        var attachments = new List<AttachmentRef>(files.Count);
        foreach (var file in files)
        {
            // Some browsers send a whole path.
            var name = file.FileName[(file.FileName.LastIndexOfAny(['/', '\\']) + 1)..];
            await using var content = file.OpenReadStream();
            var upload = new ReplyAttachmentUpload(context.Actor, id, name, string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType, file.Length, content);
            if (await store.StoreAsync(upload, context.Aborted) is not { } stored)
                return (null, UiOutcome.Invalid("One of the files was not accepted. Try another file type."));
            attachments.Add(stored);
        }
        return (attachments, null);
    }

    private static async Task<UiActionResult> MacroAsync(UiActionContext context)
    {
        if (context.Session.Service<IMacroService>() is not { } macros)
            return UiOutcome.NotFound();
        return UiOutcomes.From(await macros.RunAsync(context.Actor, new MacroId(context.Require("macro", "Macro")), ConversationFromPath(context), context.Aborted), run =>
            run.Completed && run.Outcomes.All(outcome => outcome.Value is AutomationActionApplied or AutomationActionSkipped)
                ? UiOutcome.Success("Macro applied")
                : new UiOutcome(UiOutcomeKind.Rejected, "Some macro actions did not apply",
                    [.. run.Outcomes.Select((outcome, index) => $"Action {index + 1}: {Describe(outcome)}")]));
    }

    private static string Describe(AutomationActionOutcome outcome) => outcome switch
    {
        AutomationActionApplied => "applied",
        AutomationActionSkipped skipped => "skipped (" + skipped.Reason + ")",
        AutomationActionRefused refused => "refused (" + UiFormat.Token(refused.Reason).ToLowerInvariant() + ")",
        AutomationActionFailed failed => "failed (" + failed.Code + ")",
    };

    /// <summary>Renders a canned response for this conversation into the composer (re-rendered page, nothing sent).</summary>
    private static async Task<UiActionResult> CannedAsync(UiActionContext context)
    {
        if (context.Session.Service<ICannedResponseService>() is not { } canned)
            return UiOutcome.NotFound();
        var response = context.Text("canned") ?? throw new UiInputException("Choose a canned response to insert.");
        return await canned.RenderAsync(context.Actor, new CannedResponseId(response), ConversationFromPath(context), null, context.Aborted) switch
        {
            TicketValue<RenderedCannedResponse> rendered => new UiActionResult(new UiOutcome(UiOutcomeKind.Info, "Canned response inserted — review and send", []),
                new ConversationDetailPage.ComposerState(Join(context.Raw("body"), rendered.Value.Body), null)),
            TicketFailure failure => UiOutcome.FromFailure(failure),
        };
    }

    private static string Join(string? current, string addition) => string.IsNullOrWhiteSpace(current) ? addition : current.TrimEnd() + "\n\n" + addition;

    private static async Task<UiActionResult> DraftAsync(UiActionContext context)
    {
        if (context.Session.Service<IAssistService>() is not { } assist)
            return UiOutcome.NotFound();
        return await assist.DraftReplyAsync(context.Actor, new AssistDraftRequest(ConversationFromPath(context), null, null), context.Aborted) switch
        {
            AssistSucceeded<AssistDraft> draft => new UiActionResult(new UiOutcome(UiOutcomeKind.Info, "AI draft ready — review before sending", draft.Value.Grounded ? ["Grounded in help-center articles."] : []),
                new ConversationDetailPage.ComposerState(draft.Value.Body, null)),
            AssistRefused refused => UiOutcome.Refused(refused.Reason, refused.Errors, refused.CurrentRevision),
            AssistProviderFailed failed => new UiOutcome(UiOutcomeKind.Rejected, "The assistant is unavailable", [failed.Retryable ? "Try again in a moment." : "The model provider failed."]),
        };
    }

    private static async Task<UiActionResult> SummaryAsync(UiActionContext context)
    {
        if (context.Session.Service<IAssistService>() is not { } assist)
            return UiOutcome.NotFound();
        return await assist.SummarizeAsync(context.Actor, new AssistSummaryRequest(ConversationFromPath(context)), context.Aborted) switch
        {
            AssistSucceeded<AssistSummary> summary => new UiActionResult(new UiOutcome(UiOutcomeKind.Info, "Summary generated", []),
                new ConversationDetailPage.ComposerState(context.Raw("body"), summary.Value)),
            AssistRefused refused => UiOutcome.Refused(refused.Reason, refused.Errors, refused.CurrentRevision),
            AssistProviderFailed failed => new UiOutcome(UiOutcomeKind.Rejected, "The assistant is unavailable", [failed.Retryable ? "Try again in a moment." : "The model provider failed."]),
        };
    }
}
