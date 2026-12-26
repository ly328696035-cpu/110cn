using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : IClient110RecentPartners
{
    // C666 is a frequent automatic query. Resolve the current public fields in one read,
    // without loading the other players' inventories, character lists or account profiles.
    public async Task<IReadOnlyList<Client110PartnerProfile>> ReadRecentPartnersAsync(
        LocalAccountSnapshot owner, CancellationToken token)
    {
        if (owner.Selected is not { } selected || selected.Gameplay.Client110RecentPartners is not { Length: > 0 } history)
            return [];
        if (history.Length > Client110RecentPartnerRules.Capacity)
            throw new InvalidDataException("Recent partner history exceeds its capacity");
        try
        {
            await using var db = await _factory.OpenAsync(token);
            using var query = db.CreateCommand();
            var parameters = Enumerable.Range(0, history.Length).Select(i => $"@id{i}").ToArray();
            query.CommandText = $"""
                SELECT c.account,c.id,c.created,c.name,c.level,c.job,
                    COALESCE(JSON_VALUE(CONVERT(c.gameplay_json USING utf8mb4),'$.Progression.GrowType' RETURNING UNSIGNED),0)
                FROM local_entry_characters c
                JOIN local_entry_accounts a ON a.account=@account AND a.owner=@owner AND a.epoch=@epoch
                    AND a.selected_id=@selected AND a.phase<>@exited
                WHERE c.account<>a.account AND c.id IN ({string.Join(",", parameters)})
                """;
            AddLocalExpected(query, owner);
            query.Parameters.AddWithValue("@selected", selected.Id);
            query.Parameters.AddWithValue("@exited", (int)LocalEntryPhase.Exited);
            for (int i = 0; i < history.Length; i++)
                query.Parameters.AddWithValue(parameters[i], history[i].Identity.Character);

            var result = new List<Client110PartnerProfile>(history.Length);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var identity = new LocalClient110FriendIdentity(Client110RecentPartnerRules.Server,
                    reader.GetUInt16(1), ReadLocalUtf8(reader, 0), reader.GetUInt32(2));
                result.Add(new(identity, reader.GetString(3), reader.GetByte(4), reader.GetByte(5), reader.GetByte(6)));
            }
            return result;
        }
        catch (MySqlException error)
        {
            token.ThrowIfCancellationRequested();
            throw new LocalEntryPersistenceException("Client110RecentPartnersRead", error);
        }
    }
}
