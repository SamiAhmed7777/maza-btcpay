using Microsoft.Data.Sqlite;

namespace Maza.InvoicePolicy;

// Only for disposable synthetic fixtures. Never import merchant addresses.
public sealed class FixturePool
{
    private readonly string connectionString;
    private readonly OfflineInvoicePolicy policy = new();

    public FixturePool(string databasePath)
    {
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // release OS file handles immediately, including on Windows
            DefaultTimeout = 10
        }.ToString();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS pool (
                address TEXT PRIMARY KEY,
                invoice TEXT UNIQUE,
                amount INTEGER,
                CHECK ((invoice IS NULL AND amount IS NULL) OR
                       (invoice IS NOT NULL AND amount BETWEEN 1 AND 1000000000000000000))
            )
            """;
        command.ExecuteNonQuery();
    }

    public void Preload(string address)
    {
        if (!policy.IsValidMainnetAddress(address)) throw new ArgumentException("Invalid fixture address");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO pool(address) VALUES ($address)";
        command.Parameters.AddWithValue("$address", address);
        command.ExecuteNonQuery();
    }

    public string Reserve(string invoice, string amount)
    {
        if (string.IsNullOrEmpty(invoice) || invoice.Length > 128)
            throw new ArgumentException("Invalid invoice id");
        long units = policy.ParseAmount(amount);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);

        string? existing = null;
        long priorAmount = 0;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = "SELECT address, amount FROM pool WHERE invoice = $invoice";
            lookup.Parameters.AddWithValue("$invoice", invoice);
            using var reader = lookup.ExecuteReader();
            if (reader.Read())
            {
                existing = reader.GetString(0);
                priorAmount = reader.GetInt64(1);
            }
        }
        if (existing is not null)
        {
            if (priorAmount != units) throw new InvalidOperationException("Invoice amount is immutable");
            transaction.Commit();
            return existing;
        }

        string address;
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT address FROM pool WHERE invoice IS NULL ORDER BY address LIMIT 1";
            address = select.ExecuteScalar() as string
                ?? throw new InvalidOperationException("Fixture pool exhausted");
        }
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE pool SET invoice = $invoice, amount = $amount WHERE address = $address AND invoice IS NULL";
            update.Parameters.AddWithValue("$invoice", invoice);
            update.Parameters.AddWithValue("$amount", units);
            update.Parameters.AddWithValue("$address", address);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("Reservation conflict");
        }
        transaction.Commit();
        return address;
    }
}
