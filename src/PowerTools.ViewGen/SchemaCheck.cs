using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using System.Xml.Linq;

// Compares the store model (SSDL) with the real database: the view generator never touches the DB,
// so a wrong relationship that EF still accepts only shows up at runtime as "Invalid column name".
internal static class SchemaCheck
{
    internal sealed class Db
    {
        public readonly Dictionary<string, HashSet<string>> Columns = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> RequiredColumns = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ForeignKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public static Db Load(string connectionString)
    {
        var db = new Db();
        using (var connection = new SqlConnection(connectionString))
        {
            connection.Open();

            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME, c.IS_NULLABLE, c.COLUMN_DEFAULT, c.DATA_TYPE, " +
                    "COLUMNPROPERTY(OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME)), c.COLUMN_NAME, 'IsIdentity'), " +
                    "COLUMNPROPERTY(OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME)), c.COLUMN_NAME, 'IsComputed') " +
                    "FROM INFORMATION_SCHEMA.COLUMNS c";
                command.CommandTimeout = 120;
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var table = reader.GetString(0) + "." + reader.GetString(1);
                        var column = reader.GetString(2);
                        HashSet<string> columns;
                        if (!db.Columns.TryGetValue(table, out columns))
                        {
                            db.Columns[table] = columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        }

                        columns.Add(column);

                        var dataType = reader.GetString(5);
                        var identity = !reader.IsDBNull(6) && Convert.ToInt32(reader.GetValue(6)) == 1;
                        var computed = !reader.IsDBNull(7) && Convert.ToInt32(reader.GetValue(7)) == 1;
                        if (reader.GetString(3) == "NO" && reader.IsDBNull(4) && !identity && !computed
                            && dataType != "timestamp" && dataType != "rowversion")
                        {
                            List<string> required;
                            if (!db.RequiredColumns.TryGetValue(table, out required))
                            {
                                db.RequiredColumns[table] = required = new List<string>();
                            }

                            required.Add(column);
                        }
                    }
                }
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT fk.object_id, s.name, t.name, c.name " +
                    "FROM sys.foreign_keys fk " +
                    "JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id " +
                    "JOIN sys.tables t ON t.object_id = fk.parent_object_id " +
                    "JOIN sys.schemas s ON s.schema_id = t.schema_id " +
                    "JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id";
                command.CommandTimeout = 120;
                var fks = new Dictionary<int, Tuple<string, List<string>>>();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var id = reader.GetInt32(0);
                        Tuple<string, List<string>> fk;
                        if (!fks.TryGetValue(id, out fk))
                        {
                            fks[id] = fk = Tuple.Create(reader.GetString(1) + "." + reader.GetString(2), new List<string>());
                        }

                        fk.Item2.Add(reader.GetString(3));
                    }
                }

                foreach (var fk in fks.Values)
                {
                    db.ForeignKeys.Add(Key(fk.Item1, fk.Item2));
                }
            }
        }

        return db;
    }

    public static List<string> Compare(XElement ssdl, Db db)
    {
        var results = new List<string>();
        var local = new Func<XElement, string, IEnumerable<XElement>>((e, n) => e.Elements().Where(x => x.Name.LocalName == n));
        var entityTypes = local(ssdl, "EntityType").ToDictionary(
            t => (string)t.Attribute("Name"),
            t => local(t, "Property").Select(p => (string)p.Attribute("Name")).ToList());

        // entity type name -> table (schema.table)
        var tables = new Dictionary<string, string>();
        foreach (var container in local(ssdl, "EntityContainer"))
        {
            foreach (var set in local(container, "EntitySet"))
            {
                if (set.Elements().Any(x => x.Name.LocalName == "DefiningQuery"))
                {
                    continue;
                }

                var typeName = ((string)set.Attribute("EntityType") ?? string.Empty).Split('.').Last();
                var table = (string)set.Attribute("Table") ?? (string)set.Attribute("Name");
                var schema = (string)set.Attribute("Schema") ?? "dbo";
                tables[typeName] = schema + "." + table;
            }
        }

        foreach (var pair in tables.OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase))
        {
            HashSet<string> dbColumns;
            if (!db.Columns.TryGetValue(pair.Value, out dbColumns))
            {
                results.Add("CHECK|ERR|Tabella " + pair.Value + " (entita' " + pair.Key + ") non esiste nel DB");
                continue;
            }

            List<string> props;
            if (!entityTypes.TryGetValue(pair.Key, out props))
            {
                continue;
            }

            foreach (var column in props.Where(c => !dbColumns.Contains(c)))
            {
                results.Add("CHECK|ERR|" + pair.Value + ": colonna '" + column + "' nel modello ma non nel DB (Invalid column name a runtime)");
            }

            List<string> required;
            if (db.RequiredColumns.TryGetValue(pair.Value, out required))
            {
                var modelColumns = new HashSet<string>(props, StringComparer.OrdinalIgnoreCase);
                foreach (var column in required.Where(c => !modelColumns.Contains(c)))
                {
                    results.Add("CHECK|WARN|" + pair.Value + ": colonna '" + column + "' NOT NULL senza default nel DB ma non nel modello (gli INSERT falliranno)");
                }
            }
        }

        foreach (var association in local(ssdl, "Association"))
        {
            var constraint = local(association, "ReferentialConstraint").FirstOrDefault();
            if (constraint == null)
            {
                continue;
            }

            var dependent = local(constraint, "Dependent").First();
            var role = (string)dependent.Attribute("Role");
            var end = local(association, "End").First(e => (string)e.Attribute("Role") == role);
            var typeName = ((string)end.Attribute("Type")).Split('.').Last();
            string table;
            if (!tables.TryGetValue(typeName, out table) || !db.Columns.ContainsKey(table))
            {
                continue;
            }

            var columns = local(dependent, "PropertyRef").Select(p => (string)p.Attribute("Name")).ToList();
            if (!db.ForeignKeys.Contains(Key(table, columns)))
            {
                results.Add("CHECK|WARN|Relazione " + (string)association.Attribute("Name") + ": FK " + table + "(" + string.Join(", ", columns) + ") nel modello ma senza vincolo nel DB");
            }
        }

        if (results.Count == 0)
        {
            results.Add("CHECK|OK|Modello coerente con il DB (tabelle, colonne, chiavi esterne)");
        }

        return results;
    }

    private static string Key(string table, IEnumerable<string> columns)
    {
        return table + "|" + string.Join(",", columns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
    }
}
