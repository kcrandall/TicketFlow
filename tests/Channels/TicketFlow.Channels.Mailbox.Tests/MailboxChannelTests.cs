using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Testing;

namespace TicketFlow.Channels.Mailbox.Tests;

[TestClass]
public sealed class MailboxChannelTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TicketScope Scope = TestScopes.Create(workspaceId: "acme");
    private static readonly PrincipalRef Ingestor = new ApiClientPrincipal(Scope, new ApiClientId("mailbox"));

    private sealed class FakeMailboxClient(uint uidValidity, Dictionary<uint, MailboxFetchedMessage> messages) : IMailboxClient
    {
        public Task<MailboxFolderState> OpenFolderAsync(string folder, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MailboxFolderState(uidValidity, (messages.Keys.DefaultIfEmpty(0u).Max()) + 1));

        public Task<IReadOnlyList<uint>> ListUidsAfterAsync(uint afterUid, int maxCount, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<uint>>([.. messages.Keys.Where(u => u > afterUid).Order().Take(maxCount)]);

        public Task<MailboxFetchedMessage?> FetchMessageAsync(uint uid, int maxBytes, CancellationToken cancellationToken = default)
        {
            if (!messages.TryGetValue(uid, out var msg))
                return Task.FromResult<MailboxFetchedMessage?>(null);
            if (msg.SizeBytes > maxBytes)
                return Task.FromResult<MailboxFetchedMessage?>(new MailboxFetchedMessage(uid, msg.SizeBytes, null, TooLarge: true));
            return Task.FromResult<MailboxFetchedMessage?>(msg);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeClientFactory : IMailboxClientFactory
    {
        public uint UidValidity { get; set; } = 100;
        public Dictionary<uint, MailboxFetchedMessage> Messages { get; } = [];

        public Task<IMailboxClient> ConnectAsync(MailboxEndpointConfig config, MailboxCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.FromResult<IMailboxClient>(new FakeMailboxClient(UidValidity, Messages));
    }

    private sealed class RecordingPipeline : IInboundChannelPipeline
    {
        public List<InboundChannelMessage> Received { get; } = [];
        public Func<InboundChannelMessage, InboundResult>? Handler { get; set; }

        public Task<InboundResult> ReceiveAsync(PrincipalRef actor, InboundChannelMessage message, CancellationToken cancellationToken = default)
        {
            Received.Add(message);
            if (Handler is not null)
                return Task.FromResult(Handler(message));
            return Task.FromResult<InboundResult>(new InboundRecorded(new ConversationId("c-" + Received.Count), new MessageId("m-" + Received.Count), true, false));
        }
    }

    private static MailboxFetchedMessage MimeBytes(uint uid, string messageId, string from, string subject, string textBody, string? htmlBody = null,
        string? inReplyTo = null, string[]? references = null, (string Name, string ContentType, byte[] Data)[]? attachments = null)
    {
        var mime = new MimeMessage();
        mime.MessageId = messageId;
        mime.From.Add(MailboxAddress.Parse(from));
        mime.To.Add(MailboxAddress.Parse("support@acme.example.com"));
        mime.Subject = subject;
        mime.Date = Now;
        if (inReplyTo is not null)
            mime.InReplyTo = inReplyTo;
        if (references is not null)
            foreach (var r in references)
                mime.References.Add(r);
        var builder = new BodyBuilder { TextBody = textBody, HtmlBody = htmlBody };
        if (attachments is not null)
            foreach (var (name, contentType, data) in attachments)
                builder.Attachments.Add(name, data, ContentType.Parse(contentType));
        mime.Body = builder.ToMessageBody();
        using var ms = new MemoryStream();
        mime.WriteTo(ms);
        var bytes = ms.ToArray();
        return new MailboxFetchedMessage(uid, bytes.Length, bytes);
    }

    [TestMethod]
    public async Task ParsesMimeThreadingAttachmentsAndAdvancesCheckpoints()
    {
        var clock = TestClock.Create(Now);
        var factory = new FakeClientFactory { UidValidity = 42 };
        var pdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4 invoice");
        factory.Messages[1] = MimeBytes(1, "<msg-1@customer.example.com>", "Ada Lovelace <ada@customer.example.com>", "Invoice question",
            "Please check my invoice.", "<p>Please check my invoice.</p>",
            attachments: [("invoice.pdf", "application/pdf", pdfBytes)]);
        factory.Messages[2] = MimeBytes(2, "<msg-2@customer.example.com>", "ada@customer.example.com", "Re: Invoice question",
            "Follow up", inReplyTo: "<msg-1@customer.example.com>", references: ["<root@customer.example.com>", "<msg-1@customer.example.com>"]);

        var checkpoints = new InMemoryMailboxCheckpointStore();
        var attachments = new InMemoryMailboxAttachmentStore();
        var pipeline = new RecordingPipeline();
        var poller = new MailboxPoller(factory, new StaticMailboxCredentialProvider(new MailboxCredentials("u", "p")),
            checkpoints, new MailboxMimeNormalizer(attachments), pipeline, clock);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com", maximumMessagesPerPoll: 1);

        // Bounded fetch: 1 message per poll.
        var first = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual((1, 1, 0, 0, false, 42u, 1u), (first.Fetched, first.Ingested, first.Deduplicated, first.Skipped, first.Rescanned, first.UidValidity, first.LastUid));
        Assert.AreEqual(1, pipeline.Received.Count);
        var msg1 = pipeline.Received[0];
        Assert.AreEqual("msg-1@customer.example.com", msg1.ExternalMessageId);
        Assert.AreEqual((ContactIdentityKind.Email, "ada@customer.example.com", false), (msg1.Sender.Kind, msg1.Sender.Value, msg1.Sender.Verified));
        Assert.AreEqual("Ada Lovelace", msg1.SenderDisplayName);
        Assert.AreEqual("Invoice question", msg1.Subject);
        Assert.AreEqual(1, msg1.Attachments.Count);
        CollectionAssert.AreEqual(pdfBytes, attachments.GetBytes(msg1.Attachments[0].StorageRef));

        // Second poll resumes after UID 1 and preserves In-Reply-To + References order.
        var second = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual((1, 1, 0, 0, false, 42u, 2u), (second.Fetched, second.Ingested, second.Deduplicated, second.Skipped, second.Rescanned, second.UidValidity, second.LastUid));
        var msg2 = pipeline.Received[1];
        Assert.AreEqual("msg-1@customer.example.com", msg2.InReplyTo);
        CollectionAssert.AreEqual(new[] { "root@customer.example.com", "msg-1@customer.example.com" }, msg2.References.ToArray());

        // Third poll sees nothing new.
        var third = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual(0, third.Fetched);
    }

    [TestMethod]
    public async Task UidValidityChangeTriggersSafeRescanDeduplicatedByMessageId()
    {
        var clock = TestClock.Create(Now);
        var factory = new FakeClientFactory { UidValidity = 10 };
        factory.Messages[1] = MimeBytes(1, "<m1@example.com>", "a@example.com", "One", "Body 1");
        factory.Messages[2] = MimeBytes(2, "<m2@example.com>", "a@example.com", "Two", "Body 2");

        var checkpoints = new InMemoryMailboxCheckpointStore();
        var pipeline = new RecordingPipeline();
        var poller = new MailboxPoller(factory, new StaticMailboxCredentialProvider(new MailboxCredentials("u", "p")),
            checkpoints, new MailboxMimeNormalizer(new InMemoryMailboxAttachmentStore()), pipeline, clock);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com");

        var initial = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual(2, initial.Ingested);

        // Server rebuilds folder with new UIDVALIDITY and renumbers UIDs + adds a new message.
        factory.UidValidity = 99;
        factory.Messages.Clear();
        factory.Messages[10] = MimeBytes(10, "<m1@example.com>", "a@example.com", "One", "Body 1");
        factory.Messages[11] = MimeBytes(11, "<m2@example.com>", "a@example.com", "Two", "Body 2");
        factory.Messages[12] = MimeBytes(12, "<m3@example.com>", "a@example.com", "Three", "Body 3");

        var rescan = await poller.PollAsync(Ingestor, config);
        Assert.IsTrue(rescan.Rescanned);
        Assert.AreEqual((3, 1, 2, 0, 99u, 12u), (rescan.Fetched, rescan.Ingested, rescan.Deduplicated, rescan.Skipped, rescan.UidValidity, rescan.LastUid));
        Assert.AreEqual(3, pipeline.Received.Count, "Already-seen Message-Ids were deduplicated without hitting the pipeline.");
    }

    [TestMethod]
    public async Task OversizedMessagesAreSkippedAndTransientPipelineRejectionsStopCheckpointAdvancement()
    {
        var clock = TestClock.Create(Now);
        var factory = new FakeClientFactory { UidValidity = 7 };
        factory.Messages[1] = new MailboxFetchedMessage(1, 50 * 1024 * 1024, null, TooLarge: true);
        factory.Messages[2] = MimeBytes(2, "<m2@example.com>", "a@example.com", "Hi", "Body");

        var checkpoints = new InMemoryMailboxCheckpointStore();
        var pipeline = new RecordingPipeline { Handler = _ => InboundRejected.Of(InboundRejection.Rejected, "transient") };
        var poller = new MailboxPoller(factory, new StaticMailboxCredentialProvider(new MailboxCredentials("u", "p")),
            checkpoints, new MailboxMimeNormalizer(new InMemoryMailboxAttachmentStore()), pipeline, clock);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com", maximumMessageBytes: 1024 * 1024);

        var run1 = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual((2, 0, 0, 1, 1u), (run1.Fetched, run1.Ingested, run1.Deduplicated, run1.Skipped, run1.LastUid), "Checkpoint stops at UID 1 so UID 2 retries.");

        pipeline.Handler = null;
        var run2 = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual((1, 1, 0, 0, 2u), (run2.Fetched, run2.Ingested, run2.Deduplicated, run2.Skipped, run2.LastUid));

        Assert.IsFalse(new MailboxCredentials("user", "super-secret").ToString().Contains("super-secret", StringComparison.Ordinal));
        var services = new ServiceCollection();
        services.AddTicketFlow().AddMailboxChannel();
        services.AddSingleton<IMailboxCredentialProvider>(new StaticMailboxCredentialProvider(new MailboxCredentials("u", "p")));
        services.AddSingleton<IInboundChannelPipeline>(pipeline);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.IsNotNull(provider.GetRequiredService<IMailboxCheckpointStore>());
    }

    [TestMethod]
    public async Task PoisonPillMimeMessagesAreSanitizedOrSkippedWithoutWedgingInboxOrOrphaningAttachments()
    {
        var clock = TestClock.Create(Now);
        var factory = new FakeClientFactory { UidValidity = 77 };

        // Direct unit check on NormalizeMessageId against ChannelText rules (control chars / oversized)
        Assert.IsNull(MailboxMimeNormalizer.NormalizeMessageId("<bad\tid@customer.example.com>"));
        Assert.IsNull(MailboxMimeNormalizer.NormalizeMessageId("<bad\x1bid@customer.example.com>"));
        Assert.IsNull(MailboxMimeNormalizer.NormalizeMessageId($"<{new string('x', 1100)}@customer.example.com>"));

        // UID 1: folded tabs & C0/C1 control characters in Subject, DisplayName, FileName, plus invalid Message-Id and mixed References.
        var rawSanitized = Encoding.UTF8.GetBytes(
            "From: \"Ada\tLovelace\x07\" <ada@customer.example.com>\r\n" +
            "To: support@acme.example.com\r\n" +
            "Message-ID: <bad\x1bid@customer.example.com>\r\n" +
            "In-Reply-To: <bad\x1breply@customer.example.com>\r\n" +
            "References: <good-ref@customer.example.com> <bad\x1bref@customer.example.com>\r\n" +
            "Subject: Invoice\r\n\tquestion\x07\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"b1\"\r\n" +
            "\r\n" +
            "--b1\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n" +
            "Body text\r\n" +
            "--b1\r\n" +
            "Content-Type: application/pdf\r\n" +
            "Content-Disposition: attachment; filename=\"sub/my\tfile\x07.pdf\"\r\n" +
            "\r\n" +
            "%PDF-1.4\r\n" +
            "--b1--\r\n");
        factory.Messages[1] = new MailboxFetchedMessage(1, rawSanitized.Length, rawSanitized);

        // UID 2: poison message with oversized (>1024) invalid sender address AND an attachment -> must skip without uploading attachment!
        var longLocal = new string('a', 1100);
        var rawPoisonSender = Encoding.UTF8.GetBytes(
            $"From: {longLocal}@evil.example.com\r\n" +
            "To: support@acme.example.com\r\n" +
            "Message-ID: <poison-sender@evil.example.com>\r\n" +
            "Subject: Poison\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"b2\"\r\n" +
            "\r\n" +
            "--b2\r\n" +
            "Content-Type: text/plain\r\n" +
            "\r\n" +
            "Poison body\r\n" +
            "--b2\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename=\"orphan.bin\"\r\n" +
            "\r\n" +
            "ORPHAN_PAYLOAD\r\n" +
            "--b2--\r\n");
        factory.Messages[2] = new MailboxFetchedMessage(2, rawPoisonSender.Length, rawPoisonSender);

        // UID 3: completely invalid MIME bytes (triggers FormatException) -> must skip and advance checkpoint!
        var rawCorrupt = Encoding.UTF8.GetBytes("not valid mime at all");
        factory.Messages[3] = new MailboxFetchedMessage(3, rawCorrupt.Length, rawCorrupt);

        // UID 4: valid follow-up email -> proves inbox was NOT wedged!
        factory.Messages[4] = MimeBytes(4, "<ok-4@customer.example.com>", "bob@customer.example.com", "Healthy", "Still flowing");

        var checkpoints = new InMemoryMailboxCheckpointStore();
        var attachments = new CountingAttachmentStore();
        var pipeline = new RecordingPipeline();
        var poller = new MailboxPoller(factory, new StaticMailboxCredentialProvider(new MailboxCredentials("u", "p")),
            checkpoints, new MailboxMimeNormalizer(attachments), pipeline, clock);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com");

        var result = await poller.PollAsync(Ingestor, config);
        Assert.AreEqual((4, 2, 0, 2, 77u, 4u), (result.Fetched, result.Ingested, result.Deduplicated, result.Skipped, result.UidValidity, result.LastUid));
        Assert.AreEqual(2, pipeline.Received.Count);

        var msg1 = pipeline.Received[0];
        Assert.AreEqual("uid:77:1", msg1.ExternalMessageId, "Invalid Message-Id must fall back to uid:{uidValidity}:{uid}.");
        Assert.IsNull(msg1.InReplyTo, "Invalid In-Reply-To must be dropped.");
        CollectionAssert.AreEqual(new[] { "good-ref@customer.example.com" }, msg1.References.ToArray());
        Assert.AreEqual("Invoice question", msg1.Subject);
        Assert.AreEqual("Ada Lovelace", msg1.SenderDisplayName);
        Assert.AreEqual(1, msg1.Attachments.Count);
        Assert.AreEqual("my file.pdf", msg1.Attachments[0].FileName);

        Assert.AreEqual(1, attachments.UploadCount, "Poison UID 2 must NOT upload attachments before metadata validation.");
        Assert.AreEqual("ok-4@customer.example.com", pipeline.Received[1].ExternalMessageId);
    }

    [TestMethod]
    public async Task SenderIdentityAlwaysUsesFromAndIgnoresReplyToSpoofing()
    {
        var attachments = new InMemoryMailboxAttachmentStore();
        var normalizer = new MailboxMimeNormalizer(attachments);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com");

        var spoofedRaw = Encoding.UTF8.GetBytes(
            "From: \"Attacker\" <attacker@evil.com>\r\n" +
            "Reply-To: \"Victim\" <victim@customer.com>\r\n" +
            "To: support@acme.example.com\r\n" +
            "Message-ID: <spoof-1@evil.com>\r\n" +
            "Subject: Spoofed reply\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            "\r\n" +
            "Injected body\r\n");

        var (messageId, message, skipReason) = await normalizer.NormalizeAsync(config, 1, 1, spoofedRaw, Now);
        Assert.AreEqual("spoof-1@evil.com", messageId);
        Assert.IsNull(skipReason);
        Assert.IsNotNull(message);
        Assert.AreEqual("attacker@evil.com", message.Sender.Value, "Sender must come strictly from From, never Reply-To.");
        Assert.AreEqual("Attacker", message.SenderDisplayName);

        // Missing From with only Reply-To must be skipped as missing-sender
        var replyToOnlyRaw = Encoding.UTF8.GetBytes(
            "Reply-To: victim@customer.com\r\n" +
            "To: support@acme.example.com\r\n" +
            "Message-ID: <no-from@evil.com>\r\n" +
            "Subject: Missing From\r\n" +
            "Content-Type: text/plain\r\n" +
            "\r\n" +
            "Body\r\n");

        var (_, missingFromMsg, missingFromSkip) = await normalizer.NormalizeAsync(config, 1, 2, replyToOnlyRaw, Now);
        Assert.IsNull(missingFromMsg);
        Assert.AreEqual("missing-sender", missingFromSkip);
    }

    [TestMethod]
    public async Task AutoRepliesAndBouncesAreSuppressedByDefaultWithoutUploadingAttachments()
    {
        var attachments = new CountingAttachmentStore();
        var normalizer = new MailboxMimeNormalizer(attachments);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com");

        static byte[] RawWithAttachment(string headers, string contentType = "multipart/mixed; boundary=\"b\"") => Encoding.UTF8.GetBytes(
            headers +
            "To: support@acme.example.com\r\n" +
            "Subject: Test\r\n" +
            "MIME-Version: 1.0\r\n" +
            $"Content-Type: {contentType}\r\n" +
            "\r\n" +
            "--b\r\n" +
            "Content-Type: text/plain\r\n\r\n" +
            "Automated text\r\n" +
            "--b\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename=\"report.bin\"\r\n\r\n" +
            "PAYLOAD\r\n" +
            "--b--\r\n");

        var cases = new (string ExpectedReason, byte[] Raw)[]
        {
            ("auto-submitted", RawWithAttachment("From: ooo@customer.com\r\nAuto-Submitted: auto-replied\r\n")),
            ("auto-submitted", RawWithAttachment("From: sys@customer.com\r\nAuto-Submitted: auto-generated; owner=list\r\n")),
            ("auto-submitted", RawWithAttachment("From: news@customer.com\r\nPrecedence: bulk\r\n")),
            ("auto-submitted", RawWithAttachment("From: news@customer.com\r\nPrecedence: junk\r\n")),
            ("auto-submitted", RawWithAttachment("From: list@customer.com\r\nPrecedence: list\r\n")),
            ("auto-submitted", RawWithAttachment("From: ooo@customer.com\r\nPrecedence: auto_reply\r\n")),
            ("auto-submitted", RawWithAttachment("From: exch@customer.com\r\nX-Auto-Response-Suppress: DR, OOF, AutoReply\r\n")),
            ("auto-submitted", RawWithAttachment("From: exch@customer.com\r\nX-Auto-Response-Suppress: All\r\n")),
            ("bounce", RawWithAttachment("From: relay@mx.example.com\r\nReturn-Path: <>\r\n")),
            ("bounce", RawWithAttachment("From: MAILER-DAEMON@mx.example.com\r\n")),
            ("bounce", RawWithAttachment("From: Postmaster@mx.example.com\r\n")),
            ("bounce", RawWithAttachment("From: relay@mx.example.com\r\n", "multipart/report; report-type=delivery-status; boundary=\"b\"")),
            ("bounce", Encoding.UTF8.GetBytes("From: relay@mx.example.com\r\nTo: support@acme.example.com\r\nSubject: DSN\r\nContent-Type: message/delivery-status\r\n\r\nReporting-MTA: dns; mx.example.com\r\n")),
        };

        for (var i = 0; i < cases.Length; i++)
        {
            var (expectedReason, raw) = cases[i];
            var (_, msg, skip) = await normalizer.NormalizeAsync(config, 1, (uint)(i + 1), raw, Now);
            Assert.IsNull(msg, $"Case {i} should have been skipped.");
            Assert.AreEqual(expectedReason, skip, $"Unexpected skip reason for case {i}.");
        }
        Assert.AreEqual(0, attachments.UploadCount, "Skipped bounces and auto-replies must never upload attachments.");

        // Auto-Submitted: no and non-empty Return-Path are normal human mail and must NOT be skipped.
        var normalHuman = RawWithAttachment("From: ada@customer.com\r\nReturn-Path: <ada@customer.com>\r\nAuto-Submitted: no\r\n");
        var (_, humanMsg, humanSkip) = await normalizer.NormalizeAsync(config, 1, 100, normalHuman, Now);
        Assert.IsNull(humanSkip);
        Assert.IsNotNull(humanMsg);
        Assert.AreEqual(1, attachments.UploadCount);

        // Opting out via suppressAutoReplies: false allows normalizing auto-submitted mail.
        var disabledConfig = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com", suppressAutoReplies: false);
        var (_, allowedAuto, allowedSkip) = await normalizer.NormalizeAsync(disabledConfig, 1, 101, cases[0].Raw, Now);
        Assert.IsNull(allowedSkip);
        Assert.IsNotNull(allowedAuto);
    }

    [TestMethod]
    public async Task DotAndDotDotAttachmentFileNamesAreMappedToSafeFallback()
    {
        var attachments = new InMemoryMailboxAttachmentStore();
        var normalizer = new MailboxMimeNormalizer(attachments);
        var config = new MailboxEndpointConfig(Scope, "imap-support", "imap.example.com");

        var raw = Encoding.UTF8.GetBytes(
            "From: ada@customer.example.com\r\n" +
            "To: support@acme.example.com\r\n" +
            "Message-ID: <dot-names@customer.example.com>\r\n" +
            "Subject: Dot filenames\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"b-dots\"\r\n" +
            "\r\n" +
            "--b-dots\r\n" +
            "Content-Type: text/plain\r\n\r\n" +
            "See attached\r\n" +
            "--b-dots\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename=\".\"\r\n\r\n" +
            "DATA1\r\n" +
            "--b-dots\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename=\"..\"\r\n\r\n" +
            "DATA2\r\n" +
            "--b-dots\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename=\"../../..\"\r\n\r\n" +
            "DATA3\r\n" +
            "--b-dots\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename=\"dir\\\\.\"\r\n\r\n" +
            "DATA4\r\n" +
            "--b-dots--\r\n");

        var (_, message, skipReason) = await normalizer.NormalizeAsync(config, 1, 1, raw, Now);
        Assert.IsNull(skipReason);
        Assert.IsNotNull(message);
        Assert.AreEqual(4, message.Attachments.Count);
        foreach (var attachment in message.Attachments)
            Assert.AreEqual("attachment", attachment.FileName);
    }

    [TestMethod]
    public async Task MailKitClientFactoryEnforcesSsrfAndTransportSecurity()
    {
        var creds = new MailboxCredentials("user@example.com", "secret");

        // 1. Public-IP classification blocks loopback, unspecified, RFC 1918, CGNAT, link-local/cloud metadata, Azure WireServer,
        //    multicast, ULA, documentation ranges, and IPv4-mapped private IPv6, while allowing global unicast.
        foreach (var blocked in new[]
        {
            "0.0.0.0", "127.0.0.1", "127.1.2.3", "10.0.0.1", "172.16.0.1", "172.31.255.254", "192.168.1.1",
            "100.64.0.1", "169.254.169.254", "168.63.129.16", "192.0.2.1", "198.18.0.1", "198.51.100.1", "203.0.113.1",
            "224.0.0.1", "255.255.255.255", "::", "::1", "fc00::1", "fd12:3456::1", "fe80::1", "ff02::1",
            "2001:db8::1", "2002:0808:0808::1", "::ffff:127.0.0.1", "::ffff:169.254.169.254", "::ffff:10.0.0.1",
        })
            Assert.IsFalse(MailKitMailboxClientFactory.IsPublicAddress(IPAddress.Parse(blocked)), $"{blocked} must not be treated as public.");

        foreach (var allowed in new[] { "8.8.8.8", "1.1.1.1", "2606:4700:4700::1111", "::ffff:8.8.8.8" })
            Assert.IsTrue(MailKitMailboxClientFactory.IsPublicAddress(IPAddress.Parse(allowed)), $"{allowed} must be treated as public.");

        // 2. Private IP literals, localhost/trailing-dot hostnames, and DNS answers containing any private IP are blocked BEFORE dialing.
        var dialCalls = 0;
        var blockedFactory = new MailKitMailboxClientFactory(
            allowedHosts: null,
            resolve: (host, _) => host switch
            {
                "rebind.example.com" => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.5") }),
                "meta.example.com" => Task.FromResult(new[] { IPAddress.Parse("169.254.169.254") }),
                "mapped.example.com" => Task.FromResult(new[] { IPAddress.Parse("::ffff:127.0.0.1") }),
                _ => Task.FromResult(Array.Empty<IPAddress>()),
            },
            connect: (_, _, _, _, _) =>
            {
                dialCalls++;
                return Task.FromResult<IMailboxClient>(new FakeMailboxClient(1, []));
            });

        foreach (var host in new[] { "127.0.0.1", "169.254.169.254", "[::1]", "[::ffff:127.0.0.1]", "localhost", "mail.localhost", "imap.example.com.", "rebind.example.com", "meta.example.com", "mapped.example.com", "empty.example.com" })
        {
            var cfg = new MailboxEndpointConfig(Scope, "imap-ssrf", host);
            await Assert.ThrowsExactlyAsync<MailboxConnectionBlockedException>(() => blockedFactory.ConnectAsync(cfg, creds));
        }
        Assert.AreEqual(0, dialCalls, "Blocked hosts must never reach socket connect.");

        // 3. Explicit AllowPrivateNetwork opt-in permits private relays and passes resolved IP to connect seam.
        IPAddress? dialedPrivate = null;
        var privateFactory = new MailKitMailboxClientFactory(
            allowedHosts: null,
            resolve: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }),
            connect: (ip, _, _, _, _) =>
            {
                dialedPrivate = ip;
                return Task.FromResult<IMailboxClient>(new FakeMailboxClient(1, []));
            });
        await using (await privateFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-local", "localhost", allowPrivateNetwork: true), creds))
            Assert.AreEqual(IPAddress.Loopback, dialedPrivate);
        await using (await privateFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-local-ip", "127.0.0.1", allowPrivateNetwork: true), creds))
            Assert.AreEqual(IPAddress.Loopback, dialedPrivate);

        // 4. AllowedHosts allow-list rejects wildcards, non-listed hosts, and IP literals, while permitting exact matches.
        Assert.ThrowsExactly<ArgumentException>(() => new MailKitMailboxClientFactory(["*.example.com"]));
        var allowListFactory = new MailKitMailboxClientFactory(
            allowedHosts: ["imap.allowed.example.com"],
            resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            connect: (_, _, _, _, _) => Task.FromResult<IMailboxClient>(new FakeMailboxClient(1, [])));
        await Assert.ThrowsExactlyAsync<MailboxConnectionBlockedException>(() => allowListFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-other", "imap.other.example.com"), creds));
        await Assert.ThrowsExactlyAsync<MailboxConnectionBlockedException>(() => allowListFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-ip", "93.184.216.34"), creds));
        await using var allowedClient = await allowListFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-ok", "IMAP.ALLOWED.EXAMPLE.COM"), creds);
        Assert.IsNotNull(allowedClient);

        // 5. Transport security: RequireTls uses SslOnConnect (993) or StartTls (non-993); RequireTls=false refuses cleartext auth
        //    unless AllowCleartextAuthentication=true, and NEVER uses SecureSocketOptions.Auto.
        var observedModes = new List<SecureSocketOptions>();
        var tlsFactory = new MailKitMailboxClientFactory(
            allowedHosts: null,
            resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            connect: (_, _, mode, _, _) =>
            {
                observedModes.Add(mode);
                return Task.FromResult<IMailboxClient>(new FakeMailboxClient(1, []));
            });

        await using (await tlsFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-993", "imap.example.com", port: 993, requireTls: true), creds)) { }
        await using (await tlsFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-143", "imap.example.com", port: 143, requireTls: true), creds)) { }
        await Assert.ThrowsExactlyAsync<MailboxConnectionBlockedException>(() =>
            tlsFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-no-tls", "imap.example.com", port: 143, requireTls: false), creds));
        await using (await tlsFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-cleartext-optin", "imap.example.com", port: 143, requireTls: false, allowCleartextAuthentication: true), creds)) { }

        CollectionAssert.AreEqual(
            new[] { SecureSocketOptions.SslOnConnect, SecureSocketOptions.StartTls, SecureSocketOptions.None },
            observedModes);

        // 6. DNS pinning: resolves once per ConnectAsync and falls back only across validated answers without re-resolving.
        var resolveCount = 0;
        var dialedAddresses = new List<IPAddress>();
        var pinnedFactory = new MailKitMailboxClientFactory(
            allowedHosts: null,
            resolve: (_, _) =>
            {
                resolveCount++;
                return Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("93.184.216.35") });
            },
            connect: (ip, _, _, _, _) =>
            {
                dialedAddresses.Add(ip);
                if (dialedAddresses.Count == 1)
                    throw new SocketException((int)SocketError.ConnectionRefused);
                return Task.FromResult<IMailboxClient>(new FakeMailboxClient(1, []));
            });
        await using (await pinnedFactory.ConnectAsync(new MailboxEndpointConfig(Scope, "imap-pinned", "imap.example.com"), creds)) { }
        Assert.AreEqual(1, resolveCount);
        CollectionAssert.AreEqual(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("93.184.216.35") }, dialedAddresses);
    }

    private sealed class CountingAttachmentStore : IMailboxAttachmentStore
    {
        private readonly InMemoryMailboxAttachmentStore inner = new();
        public int UploadCount { get; private set; }

        public Task<AttachmentRef> StoreAsync(TicketScope scope, string configurationId, MailboxAttachmentUpload upload, CancellationToken cancellationToken = default)
        {
            UploadCount++;
            return inner.StoreAsync(scope, configurationId, upload, cancellationToken);
        }
    }
}
