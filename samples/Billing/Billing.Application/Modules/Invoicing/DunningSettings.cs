using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions.Settings;

namespace Billing.Application.Modules.Invoicing;

/// <summary>
/// What the application's people change about dunning while it runs. The declaration is all there is: the page of the packages'
/// Settings module makes a form of the type and its limits, and every write keeps them. What a run needs for weeks is no
/// setting: the waits of <see cref="Workflows.InvoiceDunning"/> are part of its code, which replays.
/// </summary>
[SettingDefinitions]
internal static partial class DunningSettings {
    /// <summary>Overdue invoices at which <see cref="Objects.ClientDunning"/> escalates a client to collections.</summary>
    [Setting("dunning:collections-after", Default = 3,
        Description = "How many invoices of a client have to be overdue at the same time before the client is handed to collections.")]
    [Range(2, 20)]
    public static partial SettingDefinition<int> CollectionsAfter { get; }

    /// <summary>What a payment reminder says beside the invoice.</summary>
    [Setting("dunning:reminder", DefaultFactory = nameof(DefaultReminder),
        Description = "Who sends a payment reminder, and how it ends.")]
    public static partial SettingDefinition<ReminderMail> Reminder { get; }

    private static ReminderMail DefaultReminder() {
        return new ReminderMail { SenderName = "Billing", Closing = "Thank you for your payment." };
    }
}

/// <summary>The value of the setting <c>dunning:reminder</c>.</summary>
public sealed record ReminderMail {
    [Required, StringLength(80)]
    [Description("The name the client sees as the sender.")]
    public required string SenderName { get; init; }

    [EmailAddress, StringLength(200)]
    [Description("Where an answer goes; the sender when empty.")]
    public string? ReplyTo { get; init; }

    [StringLength(1000)]
    [Description("The last lines of the mail.")]
    public string? Closing { get; init; }
}
