using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Mail;
using Xunit;

namespace Elarion.Tests.Mail;

/// <summary>What an enqueue refuses, and what an account must have (spec 0158, FR-003, FR-006, FR-013, FR-014, FR-046, FR-054).</summary>
public sealed class MailRulesTests {
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 8, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];
    private static readonly OutgoingMail Mail = new() { To = "ada@example.com", Subject = "Invoice 17", Text = "Dear Ada" };

    [Fact]
    public void TheStateOfAMail_IsWrittenByName_InAnAnswerAndInAStoredEvent() {
        var json = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        Assert.Equal("\"Bounced\"", JsonSerializer.Serialize(MailState.Bounced, json));
        Assert.Equal("\"AlreadyEnqueued\"", JsonSerializer.Serialize(EnqueuedMailOutcome.AlreadyEnqueued, json));
    }

    [Theory]
    [InlineData("ada@example.com")]
    [InlineData("ada.lovelace+invoices@mail.example.co.uk")]
    [InlineData("o'brien@example.com")]
    [InlineData("jörg@müller.example")]
    [InlineData("a@b")]
    public void FR003_AnAddress_IsTaken(string address) {
        Assert.Null(MailRules.Check(Mail with { To = address, ReplyTo = address }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ada")]
    [InlineData("@example.com")]
    [InlineData("ada@")]
    [InlineData("ada@example.com, bob@example.com")]
    [InlineData("Ada <ada@example.com>")]
    [InlineData("\"ada l\"@example.com")]
    [InlineData("ada@[127.0.0.1]")]
    [InlineData("ada@127.0.0.1")]
    [InlineData("ada@example.com.")]
    [InlineData("ada..l@example.com")]
    [InlineData(".ada@example.com")]
    [InlineData("ada@example.com\r\nBcc: eve@example.com")]
    [InlineData("ada@exa mple.com")]
    [InlineData("ada@b@example.com")]
    public void FR003_WhatIsNoPlainAddress_IsRefused(string address) {
        Assert.Equal((MailErrorCodes.InvalidRecipient, ErrorKind.Validation),
            (MailRules.Check(Mail with { To = address })!.Code, MailRules.Check(Mail with { To = address })!.Kind));
        Assert.Equal(MailErrorCodes.InvalidReplyTo, MailRules.Check(Mail with { ReplyTo = address })!.Code);
    }

    [Fact]
    public void FR002_FR003_TextsAndTheirLimits() {
        Assert.Null(Code(Mail with { Subject = new string('s', 512), Text = new string('t', 262_144) }));
        Assert.Null(Code(Mail with { Text = null, Html = "<p>Dear Ada 👋</p>" }));
        Assert.Equal(MailErrorCodes.InvalidSubject, Code(Mail with { Subject = new string('s', 513) }));
        Assert.Equal(MailErrorCodes.InvalidSubject, Code(Mail with { Subject = " " }));
        Assert.Equal(MailErrorCodes.InvalidSubject, Code(Mail with { Subject = "Invoice\r\nBcc: eve@example.com" }));
        Assert.Equal(MailErrorCodes.InvalidText, Code(Mail with { Text = null }));
        Assert.Equal(MailErrorCodes.InvalidText, Code(Mail with { Text = "a\0b" }));
        Assert.Equal(MailErrorCodes.InvalidText, Code(Mail with { Html = "half \ud83d of a pair" }));
        // Bytes and not characters, and both parts together.
        Assert.Equal(MailErrorCodes.TooLarge, Code(Mail with { Text = new string('ü', 131_073) }));
        Assert.Equal(MailErrorCodes.TooLarge, Code(Mail with { Text = new string('t', 200_000), Html = new string('h', 62_145) }));
    }

    [Fact]
    public void FR003_FilesAndTheirLimits() {
        Assert.Null(Code(WithFiles([.. Enumerable.Repeat(File("a.pdf"), 5)])));
        Assert.Equal(MailErrorCodes.InvalidFile, Code(WithFiles([.. Enumerable.Repeat(File("a.pdf"), 6)])));
        foreach (var name in new[] { null, "", " ", "a/b.pdf", "a\\b.pdf", "..", "a\nb", new string('n', 256) })
            Assert.Equal(MailErrorCodes.InvalidFile, Code(WithFiles(File(name))));
        Assert.Equal(MailErrorCodes.InvalidFile, Code(WithFiles(new ElarionFile(Png, "application/pdf\r\nX: y") { FileName = "a.pdf" })));
        Assert.Null(Code(WithFiles(File("a.pdf", 15_000_000))));
        Assert.Equal(MailErrorCodes.TooLarge, Code(WithFiles(File("a.pdf", 7_500_000), File("b.pdf", 7_500_001))));

        static OutgoingMail WithFiles(params ElarionFile[] files) {
            return Mail with { Attachments = files };
        }

        static ElarionFile File(string? name, int size = 1) {
            return new ElarionFile(new byte[size], "application/pdf") { FileName = name };
        }
    }

    [Fact]
    public void FR003_InlineImagesAndTheirLimits() {
        var html = Mail with { Html = "<img src=\"cid:logo\">" };
        Assert.Null(Code(html with { InlineImages = [Image("logo"), Image("logo@acme.example")] }));
        Assert.Equal(MailErrorCodes.InvalidImage, Code(Mail with { InlineImages = [Image("logo")] }));
        Assert.Equal(MailErrorCodes.InvalidImage, Code(html with { InlineImages = [Image("logo"), Image("logo")] }));
        foreach (var id in new[] { "", "a b", "<logo>", "lögo", new string('i', 256) })
            Assert.Equal(MailErrorCodes.InvalidImage, Code(html with { InlineImages = [Image(id)] }));
        Assert.Equal(MailErrorCodes.InvalidImage, Code(html with { InlineImages = [Image("logo", "image/svg+xml")] }));
        // The first bytes say what it is, not the content type.
        Assert.Equal(MailErrorCodes.InvalidImage, Code(html with { InlineImages = [Image("logo", "image/jpeg")] }));
        Assert.Equal(MailErrorCodes.InvalidImage, Code(html with { InlineImages = [.. Enumerable.Range(0, 11).Select(static n => Image($"i{n}"))] }));

        static InlineImage Image(string id, string type = "image/png") {
            return new InlineImage(id, new ElarionFile(Png, type));
        }
    }

    [Fact]
    public void FR046_FR054_ConfidentialMails_AndTheUnsubscribeAddress() {
        var url = new Uri("https://acme.example/unsubscribe?token=abc");
        Assert.Null(Code(Mail with { Unsubscribe = url }));
        foreach (var other in new[] {
                     new Uri("http://acme.example/u"), new Uri("/u", UriKind.Relative), new Uri("https://me@acme.example/u"), new Uri("mailto:u@acme.example"),
                     new Uri("https://acme.example/" + new string('u', 900))
                 })
            Assert.Equal(MailErrorCodes.InvalidUnsubscribe, Code(Mail with { Unsubscribe = other }));

        Assert.Null(Code(Mail with { Confidential = true }));
        Assert.Equal(MailErrorCodes.NotConfidential, Code(Mail with { Confidential = true, Unsubscribe = url }));
        Assert.Equal(MailErrorCodes.NotConfidential,
            Code(Mail with { Confidential = true, Attachments = [new ElarionFile(Png, "image/png") { FileName = "a.png" }] }));
    }

    [Fact]
    public void FR006_AMail_ExpiresAfterItIsDue_AndSixDaysAfterItAtTheLatest() {
        Assert.Equal((Now, Now.AddDays(6)), MailRules.Times(null, Now).Value);
        Assert.Equal((Now, Now.AddDays(6)), MailRules.Times(new MailSendOptions { DueAt = Now.AddDays(-1) }, Now).Value);
        Assert.Equal((Now.AddDays(30), Now.AddDays(36)), MailRules.Times(new MailSendOptions { DueAt = Now.AddDays(30) }, Now).Value);
        foreach (var expires in new[] { Now, Now.AddSeconds(-1), Now.AddDays(6).AddSeconds(1) })
            Assert.Equal(MailErrorCodes.InvalidTime, MailRules.Times(new MailSendOptions { ExpiresAt = expires }, Now).Error.Code);
        // What the database keeps, so that every attempt sends the same bytes.
        Assert.Equal(Now.AddHours(1), MailRules.Times(new MailSendOptions { ExpiresAt = Now.AddHours(1).AddTicks(7) }, Now).Value.ExpiresAt);
    }

    [Fact]
    public void FR013_FR014_FR037_AnAccount_HasWhatItsServiceNeeds() {
        var resend = new MailAccount { Service = MailService.Resend, Name = "acme", ApiKey = "test_key", From = "Acme GmbH <billing@acme.example>" };
        var relay = new MailAccount { Service = MailService.Relay, Name = "relay", ApiKey = "test_key", Address = new Uri("https://relay.example/mail") };
        Assert.Equal((null, null), (MailRules.Problem(resend), MailRules.Problem(relay)));

        Assert.Contains("no sender", MailRules.Problem(resend with { From = null }));
        Assert.Contains("sender", MailRules.Problem(resend with { From = "Acme" }));
        Assert.Contains("no API key", MailRules.Problem(relay with { ApiKey = " " }));
        Assert.Contains("no address", MailRules.Problem(relay with { Address = null }));
        Assert.Contains("address", MailRules.Problem(relay with { Address = new Uri("ftp://relay.example") }));
        Assert.Contains("address", MailRules.Problem(relay with { Address = new Uri("https://relay.example/?key=1") }));
        Assert.Contains("no name", MailRules.Problem(relay with { Name = "" }));
        // FR-027: a key that was pasted with a line break is refused without being written anywhere.
        var broken = MailRules.Problem(resend with { ApiKey = "test_secret\n" });
        Assert.Contains("API key", broken);
        Assert.DoesNotContain("test_secret", broken + resend);
    }

    private static string? Code(OutgoingMail mail) {
        return MailRules.Check(mail)?.Code;
    }
}
