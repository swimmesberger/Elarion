using Elarion.Sql;

namespace Elarion.Connections.PostgreSql;

/// <summary>A call this node took to ask its connection.</summary>
internal sealed record TakenClientCall {
    public string? ConnectionId { get; init; }

    public string? PrincipalId { get; init; }

    public required string Name { get; init; }

    public required string Arguments { get; init; }

    /// <summary>How long the caller still waits, by the database's clock.</summary>
    public required double SecondsLeft { get; init; }
}

/// <summary>What became of a call this node sent out.</summary>
internal sealed record SentClientCall {
    public required bool Taken { get; init; }

    public short? Outcome { get; init; }

    public string? Result { get; init; }

    public string? Error { get; init; }
}

/// <summary>A call nobody took yet.</summary>
internal sealed record OpenClientCall {
    public required Guid Id { get; init; }

    public string? ConnectionId { get; init; }

    public string? PrincipalId { get; init; }
}

/// <summary>
/// The statements on <c>elarion_client_calls</c>. Every time in them is the database's, so the clocks of the nodes do not
/// matter; <c>@window</c> is how long a node may still take a call.
/// </summary>
internal static partial class ClientCallStatements {
    [SqlQuery("""
        INSERT INTO elarion_client_calls (id, connection_id, principal_id, name, arguments, created_at, expires_at)
        VALUES (@id, @connectionId, @principalId, @name, @arguments, now(), now() + @timeout)
        """)]
    public static partial SqlQuery Insert(Guid id, string? connectionId, string? principalId, string name, string arguments,
        TimeSpan timeout);

    [SqlQuery("""
        UPDATE elarion_client_calls SET taken_at = now()
        WHERE id = @id AND taken_at IS NULL AND created_at > now() - @window AND expires_at > now()
        RETURNING connection_id, principal_id, name, arguments,
            extract(epoch FROM expires_at - now())::double precision AS seconds_left
        """)]
    public static partial SqlQuery<TakenClientCall?> Take(Guid id, TimeSpan window);

    [SqlQuery("""
        UPDATE elarion_client_calls SET taken_at = NULL WHERE id = @id AND created_at > now() - @window
        """)]
    public static partial SqlQuery<int> GiveBack(Guid id, TimeSpan window);

    [SqlQuery("SELECT count(*) FROM elarion_client_calls WHERE id = @id AND expires_at > now()")]
    public static partial SqlQuery<long> CountWaiting(Guid id);

    [SqlQuery("UPDATE elarion_client_calls SET outcome = @outcome, result = @result, error = @error WHERE id = @id")]
    public static partial SqlQuery<int> Answer(Guid id, short outcome, string? result, string? error);

    [SqlQuery("""
        SELECT taken_at IS NOT NULL AS taken, outcome, result, error FROM elarion_client_calls WHERE id = @id
        """)]
    public static partial SqlQuery<SentClientCall?> Read(Guid id);

    [SqlQuery("DELETE FROM elarion_client_calls WHERE id = @id AND taken_at IS NULL")]
    public static partial SqlQuery<int> DeleteUntaken(Guid id);

    [SqlQuery("DELETE FROM elarion_client_calls WHERE id = @id")]
    public static partial SqlQuery<int> Delete(Guid id);

    [SqlQuery("""
        SELECT id, connection_id, principal_id FROM elarion_client_calls
        WHERE taken_at IS NULL AND created_at > now() - @window
        """)]
    public static partial SqlQuery<List<OpenClientCall>> Open(TimeSpan window);

    [SqlQuery("DELETE FROM elarion_client_calls WHERE expires_at < now() - @grace")]
    public static partial SqlQuery<int> DeleteLeftOver(TimeSpan grace);
}
