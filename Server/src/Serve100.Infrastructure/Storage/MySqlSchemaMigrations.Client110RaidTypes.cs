using MySqlConnector;

namespace Serve100.Infrastructure.Storage;

internal static partial class MySqlSchemaMigrations
{
    // An interrupted v16 upgrade can have the first or both atomic ALTERs
    // committed. Only that ordered prefix of complete definitions is valid.
    private static async Task ResolveRaidTypeDefinitionsAsync(MySqlConnection db,
        IReadOnlyDictionary<string, (string Type, string? Engine)> present,
        MySqlTableDefinition[] definitions, int marked, CancellationToken token)
    {
        bool previousIsLegacy = false;
        foreach (var (table, _) in MySqlSchemaDefinition.Client110RaidTypeChecks)
        {
            int index = Array.FindIndex(definitions, definition => definition.Name == table);
            if (index < 0) continue; // No local-entry module.
            var original = MySqlSchemaDefinition.RaidTables.Single(definition => definition.Name == table);
            var legacy = MySqlSchemaDefinition.Format16RaidTableWithIdentity(original);
            if (present.ContainsKey(table))
            {
                bool current;
                try
                {
                    await MySqlSchemaValidator.ValidateTableAsync(db, definitions[index], token);
                    current = true;
                }
                catch (InvalidDataException)
                {
                    // Before v11 the separate identity migration owns the FK.
                    definitions[index] = legacy;
                    if (marked < 11)
                        await ValidateRaidLedgerDefinitionAsync(db, original, definitions,
                            present.ContainsKey(MySqlSchemaDefinition.RaidCharacterIdentities.Name), token);
                    else
                        await MySqlSchemaValidator.ValidateTableAsync(db, legacy, token);
                    current = false;
                }
                if (current)
                {
                    if (previousIsLegacy)
                        throw new InvalidDataException("Raid type checks are not a recognized migration prefix.");
                    continue;
                }
            }
            definitions[index] = legacy;
            previousIsLegacy = true;
        }
    }

    private static async Task PublishClient110RaidTypesAsync(MySqlConnection db,
        MySqlTableDefinition[] definitions, CancellationToken token)
    {
        // The maintenance lock and database identity are checked by PrepareAsync.
        // Reject missing tables, unrelated drift or broken guards before either DDL.
        var present = await MySqlSchemaValidator.ReadTablesAsync(db, token);
        await ValidateBusinessCatalogAsync(db, present, definitions, localEntry: true, validateFateExchangeGuards: true, token);
        foreach (var (table, constraint) in MySqlSchemaDefinition.Client110RaidTypeChecks)
        {
            var current = MySqlSchemaDefinition.ForModule("local-entry").Single(definition => definition.Name == table);
            if (definitions.Single(definition => definition.Name == table) == current)
                continue;
            await ExecuteAsync(db, $"""
                ALTER TABLE {table}
                    DROP CHECK {constraint},
                    ADD CONSTRAINT {constraint} {MySqlSchemaDefinition.Client110RaidTypeCheck}
                """, token);
            await MySqlSchemaValidator.ValidateTableAsync(db, current, token);
        }
        using var publish = new MySqlCommand(
            "UPDATE s9a1_storage_state SET format_version=17 WHERE singleton=1 AND format_version=16", db);
        if (await publish.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidDataException("Raid type migration lost the expected v16 storage baseline.");
    }
}
