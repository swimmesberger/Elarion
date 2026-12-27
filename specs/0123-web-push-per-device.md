---
type: Specification
title: "Spec 0123: Web Push per device"
description: "A notification is enqueued in the caller's transaction as one message for each device of its recipients, so a device whose push service fails is tried again alone, at the time the service names."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:15:00Z }
status: stable
---
# Spec 0123: Web Push per device

## Intent

[Web Push](../docs/capabilities/web-push.mdx) is the baseline: `IWebPushSender.SendToUsersAsync` sends to every device of its
recipients at once and tries nothing again. An application that must not lose a notification calls it from a job or a
consumer, whose retry sends to all devices again, also to those that got the notification. After this change a handler
enqueues a notification with its other writes. Each device gets it as a message of a [queue](0126-queues.md) of its own, so
only the device that failed is tried again, and nothing is sent for a change that was rolled back.

```csharp
public sealed class FailDeploy(ISqlSession db, IWebPushQueue push) : IHandler<FailDeployCommand> {
    public async ValueTask<Result> HandleAsync(FailDeployCommand command, CancellationToken ct) {
        await db.ExecuteAsync($"UPDATE deploys SET state = 'failed' WHERE id = {command.Id}", ct);
        await push.EnqueueToUsersAsync(command.Operators, new WebPushMessage { Title = "Deploy failed", Body = command.Reason }, ct);
        return Result.Success();
    }
}
```

## User scenarios

### A failed device is tried again alone (P1)

- **Given** a user with a phone and a laptop, **when** a handler enqueues a notification and the phone's push service answers
  an error, **then** the laptop gets it once, and the phone gets it on a later attempt.
- **Given** a push service that answers 429 with the time to come back, **when** a notification is sent, **then** the next
  attempt for the device waits that long and no attempt is used up.
- **Given** a handler that enqueues a notification and then fails, **when** its transaction rolls back, **then** nothing is sent.

### What cannot be delivered ends (P1)

- **Given** a device the push service reports gone, **when** its message is handled, **then** the subscription is deleted and
  the message is done.
- **Given** a refusal that another attempt does not heal, such as a wrong key pair, **when** a message is handled, **then** it is
  a dead message with the push service's reason, and an operator can send it again.
- **Given** a notification whose time to live has passed, **when** its next attempt is due, **then** it is not sent.
- **Given** a device that another user signed in on after the notification was enqueued, **when** its message is handled,
  **then** the notification is not sent to that device.

## Requirements

- **FR-001**: `IWebPushQueue.EnqueueToUsersAsync` MUST write one message for each subscription of the recipients in the
  caller's transaction and answer how many there are.
- **FR-002**: A message MUST be handled without regard to the messages of other devices: its failure MUST NOT send a
  notification to another device again.
- **FR-003**: A network error, a timeout, 408, 429 and 5xx MUST lead to another attempt by the rules of the queue. When the push
  service names a time to come back, the next attempt MUST wait for it without using up an attempt.
- **FR-004**: Any other refusal than 404 and 410 MUST make the message a dead one at once, with the status and the push
  service's reason in its error.
- **FR-005**: 404, 410, malformed keys and an endpoint that is not allowed MUST delete the subscription and end the message.
- **FR-006**: A notification MUST NOT be sent once its time to live has passed by more than a minute, and an attempt MUST tell
  the push service the time that is left.
- **FR-007**: A message MUST NOT be sent to a subscription that belongs to another user than when it was enqueued, or that is
  gone.
- **FR-008**: A notification that does not fit one push message MUST be refused when it is enqueued.
- **FR-009**: A stored message MUST NOT hold the subscription's endpoint or keys.
- **FR-010**: `IWebPushSender.SendToSubscriptionAsync` MUST send to one subscription at once and answer what the push service
  did: delivered, removed, refused or failed, with its reason and the time to come back.
- **FR-011**: Without the durable stores `IWebPushQueue` MUST send at once, without a retry.
- **FR-012**: The durable queue MUST work on PostgreSQL and SQLite.

## Success criteria

- **SC-001**: After an outage of one push service, each device that was reachable has got each notification once, and each
  device of the service that failed gets it as soon as the service is back, within its time to live.

## Out of scope

- A receipt that the device showed the notification: Web Push has none.
- Merging the notifications of one tag before they are sent: the device replaces a shown one by its tag.

## Decisions

- [ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), "What the
  other packages gain".
- [ADR-0076](../docs/decisions/0076-web-push.md), amended: the retry it left to the caller is a message per device.
