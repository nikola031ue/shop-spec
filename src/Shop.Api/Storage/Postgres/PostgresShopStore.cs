using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Shop.Api.Domain;

namespace Shop.Api.Storage.Postgres;

/// <summary>PostgreSQL (CNPG) store: plain Npgsql and hand-written SQL (research R7, R9, R12).</summary>
public sealed class PostgresShopStore(string connectionString) : IShopStore, IAsyncDisposable
{
    /// <summary>Advisory lock key for schema set-up and admin bootstrap ("SHOP" + 1).</summary>
    private const long InitLockKey = 0x5348_4F50_0001;

    private const string ItemColumns = "id, name, stock, price_cents, created_at, updated_at";
    private const string OrderColumns =
        "reference, created_at, status, wallet_address, total_cents, lines, paying_account, deadline, " +
        "paid_tx, paid_log_index, paid_block, paid_at";

    private const string PaymentColumns =
        "tx_hash, log_index, block, block_time, from_account, to_address, value_base_units, order_reference, " +
        "unmatched_reason, received_at";

    /// <summary>The partial unique index behind FR-005a (one waiting order per paying account).</summary>
    private const string OneWaitingIndex = "orders_one_waiting_per_account";
    private const string AdminColumns = "password_hash, initial, changed_at, session_version";
    private const string LockoutColumns = "account, address, failed_count, failed_window_start, locked_until";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly NpgsqlDataSource _dataSource = NpgsqlDataSource.Create(connectionString);

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    public async Task InitializeAsync(Func<AdminRecord?, AdminRecord?> bootstrapAdmin, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await ExecuteAsync(conn, "SELECT pg_advisory_lock(@key)", ct, ("key", InitLockKey));
        try
        {
            await ExecuteAsync(conn, """
                CREATE TABLE IF NOT EXISTS schema_version (
                    version    integer     PRIMARY KEY,
                    applied_at timestamptz NOT NULL DEFAULT now())
                """, ct);
            var applied = new HashSet<int>();
            await using (var cmd = new NpgsqlCommand("SELECT version FROM schema_version", conn))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    applied.Add(reader.GetInt32(0));
                }
            }

            foreach (var (version, sql) in Scripts().Where(s => !applied.Contains(s.Version)))
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                await ExecuteAsync(conn, sql, ct);
                await ExecuteAsync(conn, "INSERT INTO schema_version (version) VALUES (@v)", ct, ("v", version));
                await tx.CommitAsync(ct);
            }

            var next = bootstrapAdmin(await ReadAdminAsync(conn, forUpdate: false, ct));
            if (next is not null)
            {
                await ExecuteAsync(conn, $"""
                    INSERT INTO admin (id, {AdminColumns})
                    VALUES (1, @hash, @initial, @changed, @version)
                    ON CONFLICT (id) DO UPDATE SET password_hash = @hash, initial = @initial, changed_at = @changed,
                        session_version = @version
                    """, ct, AdminParameters(next));
            }
        }
        finally
        {
            await ExecuteAsync(conn, "SELECT pg_advisory_unlock(@key)", CancellationToken.None, ("key", InitLockKey));
        }
    }

    public async Task PingAsync(CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("SELECT 1");
        await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<Page<Item>> ListItemsAsync(string? query, int page, int pageSize, CancellationToken ct)
    {
        var pattern = string.IsNullOrEmpty(query) ? null : "%" + EscapeLike(query) + "%";
        const string Filter = @"WHERE @pattern::text IS NULL OR name ILIKE @pattern ESCAPE '\'";
        await using var conn = await _dataSource.OpenConnectionAsync(ct);

        var items = new List<Item>();
        await using (var cmd = Command(conn, $"""
            SELECT {ItemColumns} FROM items {Filter}
            ORDER BY name_key COLLATE "C", id LIMIT @limit OFFSET @offset
            """, ("pattern", Text(pattern)), ("limit", pageSize), ("offset", (page - 1) * pageSize)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                items.Add(ReadItem(reader));
            }
        }

        await using var count = Command(conn, $"SELECT count(*) FROM items {Filter}", ("pattern", Text(pattern)));
        var total = (long)(await count.ExecuteScalarAsync(ct))!;
        return new Page<Item>(items, page, pageSize, total);
    }

    public async Task<Item?> GetItemAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, $"SELECT {ItemColumns} FROM items WHERE id = @id", ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadItem(reader) : null;
    }

    public async Task<ItemWrite> CreateItemAsync(Guid id, ItemDraft draft, DateTimeOffset now, CancellationToken ct)
    {
        now = StoreTime.Truncate(now);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, $"""
            INSERT INTO items ({ItemColumns}, name_key) VALUES (@id, @name, @stock, @price, @now, @now, @key)
            ON CONFLICT (name_key) DO NOTHING
            RETURNING {ItemColumns}
            """, ("id", id), ("name", draft.Name), ("stock", draft.Stock), ("price", draft.PriceCents),
            ("now", now), ("key", draft.NameKey));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ItemWrite(ItemWriteStatus.Ok, ReadItem(reader))
            : new ItemWrite(ItemWriteStatus.NameExists);
    }

    public async Task<ItemWrite> UpdateItemAsync(Guid id, ItemDraft draft, DateTimeOffset now, CancellationToken ct)
    {
        now = StoreTime.Truncate(now);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, $"""
            UPDATE items SET name = @name, name_key = @key, stock = @stock, price_cents = @price, updated_at = @now
            WHERE id = @id
            RETURNING {ItemColumns}
            """, ("id", id), ("name", draft.Name), ("stock", draft.Stock), ("price", draft.PriceCents),
            ("now", now), ("key", draft.NameKey));
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? new ItemWrite(ItemWriteStatus.Ok, ReadItem(reader))
                : new ItemWrite(ItemWriteStatus.NotFound);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new ItemWrite(ItemWriteStatus.NameExists);
        }
    }

    public async Task<bool> DeleteItemAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        return await ExecuteAsync(conn, "DELETE FROM items WHERE id = @id", ct, ("id", id)) == 1;
    }

    public async Task<PlaceOrderResult> PlaceOrderAsync(NewOrder order, CancellationToken ct)
    {
        var createdAt = StoreTime.Truncate(order.CreatedAt);
        var ids = order.Lines.Select(l => l.ItemId).ToArray();
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        if (await WaitingReferenceAsync(conn, order.PayingAccount, ct) is { } waiting)
        {
            return PlaceOrderResult.Waiting(waiting);
        }

        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lock the rows in id order so concurrent orders never deadlock (research R9).
        var current = new Dictionary<Guid, (string Name, int Stock, long Price)>();
        await using (var cmd = Command(conn,
            "SELECT id, name, stock, price_cents FROM items WHERE id = ANY(@ids) ORDER BY id FOR UPDATE",
            ("ids", ids)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                current[reader.GetGuid(0)] = (reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3));
            }
        }

        var problems = new List<OrderProblem>();
        var lines = new List<OrderLine>();
        foreach (var line in order.Lines)
        {
            if (!current.TryGetValue(line.ItemId, out var item))
            {
                problems.Add(new OrderProblem(line.ItemId, ProblemKind.Removed));
            }
            else if (item.Price != line.ExpectedUnitPriceCents)
            {
                problems.Add(new OrderProblem(line.ItemId, ProblemKind.Price, item.Price, item.Stock));
            }
            else if (item.Stock < line.Quantity)
            {
                problems.Add(new OrderProblem(line.ItemId, ProblemKind.Stock, CurrentStock: item.Stock));
            }
            else
            {
                // Price from the store row, never from the request.
                lines.Add(new OrderLine(line.ItemId, item.Name, item.Price, line.Quantity));
            }
        }

        if (problems.Count > 0)
        {
            await tx.RollbackAsync(ct);
            return PlaceOrderResult.Rejected(problems);
        }

        await ExecuteAsync(conn, """
            UPDATE items SET stock = items.stock - v.q, updated_at = @now
            FROM unnest(@ids, @qs) AS v(id, q) WHERE items.id = v.id
            """, ct, ("ids", ids), ("qs", order.Lines.Select(l => l.Quantity).ToArray()), ("now", createdAt));

        var placed = new Order(order.Reference, createdAt, OrderStatus.PendingPayment, order.WalletAddress,
            lines.Sum(l => checked(l.UnitPriceCents * l.Quantity)), lines, order.PayingAccount,
            StoreTime.Truncate(order.Deadline));
        int inserted;
        try
        {
            inserted = await ExecuteAsync(conn, """
                INSERT INTO orders (reference, created_at, status, wallet_address, total_cents, lines, paying_account, deadline)
                VALUES (@ref, @at, @status, @wallet, @total, @lines, @account, @deadline)
                ON CONFLICT (reference) DO NOTHING
                """, ct, ("ref", placed.Reference), ("at", createdAt), ("status", placed.Status),
                ("wallet", placed.WalletAddress), ("total", placed.TotalCents), ("lines", Jsonb(placed.Lines)),
                ("account", placed.PayingAccount), ("deadline", placed.Deadline));
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation && e.ConstraintName == OneWaitingIndex)
        {
            // A concurrent checkout with the same account won (FR-005a); nothing of this one stays.
            await tx.RollbackAsync(ct);
            return await WaitingReferenceAsync(conn, order.PayingAccount, ct) is { } winner
                ? PlaceOrderResult.Waiting(winner)
                : throw new InvalidOperationException("The waiting order vanished during checkout; retry.", e);
        }

        if (inserted == 0)
        {
            await tx.RollbackAsync(ct);
            return PlaceOrderResult.Taken;
        }

        await tx.CommitAsync(ct);
        return PlaceOrderResult.Placed(placed);
    }

    public async Task<Page<Order>> ListOrdersAsync(int page, int pageSize, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var orders = new List<Order>();
        await using (var cmd = Command(conn, $"""
            SELECT {OrderColumns} FROM orders ORDER BY created_at DESC, reference DESC LIMIT @limit OFFSET @offset
            """, ("limit", pageSize), ("offset", (page - 1) * pageSize)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                orders.Add(ReadOrder(reader));
            }
        }

        await using var count = Command(conn, "SELECT count(*) FROM orders");
        return new Page<Order>(orders, page, pageSize, (long)(await count.ExecuteScalarAsync(ct))!);
    }

    public async Task<Order?> GetOrderAsync(string reference, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, $"SELECT {OrderColumns} FROM orders WHERE reference = @ref", ("ref", reference));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadOrder(reader) : null;
    }

    public async Task<TransferOutcome> RecordTransferAsync(ChainTransfer transfer, DateTimeOffset receivedAt, CancellationToken ct)
    {
        var t = transfer;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Cheap idempotence check first; the primary key below settles any race.
        await using (var seen = Command(conn, "SELECT 1 FROM payments WHERE tx_hash = @tx AND log_index = @log",
            ("tx", t.Tx), ("log", t.LogIndex)))
        {
            if (await seen.ExecuteScalarAsync(ct) is not null)
            {
                await tx.RollbackAsync(ct);
                return TransferOutcome.AlreadyRecorded;
            }
        }

        // The account's waiting order (at most one, FR-005a), locked so a concurrent delivery or the
        // expiry job sees the result; else its latest order, for the reason.
        Order? waiting = null, latest = null;
        await using (var cmd = Command(conn, $"""
            SELECT {OrderColumns} FROM orders WHERE paying_account = @from AND status = 'PendingPayment' FOR UPDATE
            """, ("from", t.From)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                waiting = ReadOrder(reader);
            }
        }

        if (waiting is null)
        {
            await using var cmd = Command(conn, $"""
                SELECT {OrderColumns} FROM orders WHERE paying_account = @from AND wallet_address = @to
                ORDER BY created_at DESC LIMIT 1
                """, ("from", t.From), ("to", t.To));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                latest = ReadOrder(reader);
            }
        }

        var (paid, reason) = PaymentMatching.Decide(t, waiting, latest);
        var inserted = await ExecuteAsync(conn, $"""
            INSERT INTO payments ({PaymentColumns})
            VALUES (@tx, @log, @block, @time, @from, @to, @value, @order, @reason, @received)
            ON CONFLICT (tx_hash, log_index) DO NOTHING
            """, ct, ("tx", t.Tx), ("log", t.LogIndex), ("block", t.Block), ("time", Time(t.BlockTime)),
            ("from", t.From), ("to", t.To), ("value", t.Value), ("order", Text(paid?.Reference)),
            ("reason", Text(reason)), ("received", Time(receivedAt)));
        if (inserted == 0)
        {
            await tx.RollbackAsync(ct);
            return TransferOutcome.AlreadyRecorded;
        }

        if (paid is not null)
        {
            var updated = await ExecuteAsync(conn, """
                UPDATE orders SET status = 'Paid', paid_tx = @tx, paid_log_index = @log, paid_block = @block, paid_at = @time
                WHERE reference = @ref AND status = 'PendingPayment'
                """, ct, ("tx", t.Tx), ("log", t.LogIndex), ("block", t.Block), ("time", Time(t.BlockTime)),
                ("ref", paid.Reference));
            if (updated != 1)
            {
                throw new InvalidOperationException($"Order {paid.Reference} changed while locked.");
            }
        }

        await tx.CommitAsync(ct);
        return paid is not null ? TransferOutcome.Paid : TransferOutcome.Unmatched;
    }

    public async Task AdvanceChainProgressAsync(ChainProgress progress, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await ExecuteAsync(conn, """
            INSERT INTO chain_progress (address, seen_through_block, seen_through_time) VALUES (@a, @b, @t)
            ON CONFLICT (address) DO UPDATE SET seen_through_block = EXCLUDED.seen_through_block,
                seen_through_time = EXCLUDED.seen_through_time
            WHERE chain_progress.seen_through_block < EXCLUDED.seen_through_block
            """, ct, ("a", progress.Address), ("b", progress.SeenThroughBlock), ("t", Time(progress.SeenThroughTime)));
    }

    public async Task<ChainProgress?> GetChainProgressAsync(string address, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn,
            "SELECT seen_through_block, seen_through_time FROM chain_progress WHERE address = @a", ("a", address));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ChainProgress(address, reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }

    public async Task<bool> IsKnownAddressAsync(string address, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, """
            SELECT EXISTS (SELECT 1 FROM orders WHERE wallet_address = @a)
                OR EXISTS (SELECT 1 FROM chain_progress WHERE address = @a)
            """, ("a", address));
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<int> ExpireDueOrdersAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Locked rows are skipped: another copy (or a payment being recorded) has them.
        var due = new List<(string Reference, List<OrderLine> Lines)>();
        await using (var cmd = Command(conn, """
            SELECT o.reference, o.lines FROM orders o
            JOIN chain_progress p ON p.address = o.wallet_address
            WHERE o.status = 'PendingPayment' AND o.deadline < @now AND o.deadline < p.seen_through_time
            ORDER BY o.deadline, o.reference
            LIMIT @limit
            FOR UPDATE OF o SKIP LOCKED
            """, ("now", Time(now)), ("limit", limit)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                due.Add((reader.GetString(0), JsonSerializer.Deserialize<List<OrderLine>>(reader.GetString(1), Json)!));
            }
        }

        if (due.Count == 0)
        {
            await tx.RollbackAsync(ct);
            return 0;
        }

        // Stock back per item (deleted items get nothing), rows locked in id order like PlaceOrder.
        var back = due.SelectMany(d => d.Lines).GroupBy(l => l.ItemId).OrderBy(g => g.Key)
            .Select(g => (Id: g.Key, Quantity: g.Sum(l => l.Quantity))).ToList();
        await ExecuteAsync(conn, "SELECT id FROM items WHERE id = ANY(@ids) ORDER BY id FOR UPDATE", ct,
            ("ids", back.Select(b => b.Id).ToArray()));
        await ExecuteAsync(conn, """
            UPDATE items SET stock = items.stock + v.q, updated_at = @now
            FROM unnest(@ids, @qs) AS v(id, q) WHERE items.id = v.id
            """, ct, ("ids", back.Select(b => b.Id).ToArray()), ("qs", back.Select(b => b.Quantity).ToArray()),
            ("now", Time(now)));
        var expired = await ExecuteAsync(conn,
            "UPDATE orders SET status = 'Expired' WHERE reference = ANY(@refs) AND status = 'PendingPayment'", ct,
            ("refs", due.Select(d => d.Reference).ToArray()));
        if (expired != due.Count)
        {
            throw new InvalidOperationException("Orders changed while locked for expiry.");
        }

        await tx.CommitAsync(ct);
        return expired;
    }

    public async Task<ShopStatistics> GetStatisticsAsync(CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT count(*) FILTER (WHERE status = 'PendingPayment'),
                   count(*) FILTER (WHERE status = 'Paid'),
                   count(*) FILTER (WHERE status = 'Expired'),
                   pg_database_size(current_database())
            FROM orders
            """);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new ShopStatistics(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    public async Task<long> CountWaitingAsync(string address, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn,
            "SELECT count(*) FROM orders WHERE wallet_address = @a AND status = 'PendingPayment'", ("a", address));
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<Page<Payment>> ListPaymentsAsync(bool unmatchedOnly, int page, int pageSize, CancellationToken ct)
    {
        var where = unmatchedOnly ? "WHERE order_reference IS NULL" : "";
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var payments = new List<Payment>();
        await using (var cmd = Command(conn, $"""
            SELECT {PaymentColumns} FROM payments {where}
            ORDER BY block_time DESC, tx_hash DESC, log_index DESC LIMIT @limit OFFSET @offset
            """, ("limit", pageSize), ("offset", (page - 1) * pageSize)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                payments.Add(new Payment(
                    reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetFieldValue<DateTimeOffset>(3),
                    reader.GetString(4), reader.GetString(5), reader.GetFieldValue<BigInteger>(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.GetFieldValue<DateTimeOffset>(9)));
            }
        }

        await using var count = Command(conn, $"SELECT count(*) FROM payments {where}");
        return new Page<Payment>(payments, page, pageSize, (long)(await count.ExecuteScalarAsync(ct))!);
    }

    private static async Task<string?> WaitingReferenceAsync(NpgsqlConnection conn, string account, CancellationToken ct)
    {
        await using var cmd = Command(conn,
            "SELECT reference FROM orders WHERE paying_account = @a AND status = 'PendingPayment'", ("a", account));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static Order ReadOrder(DbDataReader r) => new(
        r.GetString(0),
        r.GetFieldValue<DateTimeOffset>(1),
        r.GetString(2),
        r.GetString(3),
        r.GetInt64(4),
        JsonSerializer.Deserialize<List<OrderLine>>(r.GetString(5), Json)!,
        r.IsDBNull(6) ? null : r.GetString(6),
        r.GetFieldValue<DateTimeOffset>(7),
        r.IsDBNull(8) ? null : new OrderPayment(r.GetString(8), r.GetInt32(9), r.GetInt64(10), r.GetFieldValue<DateTimeOffset>(11)));

    public async Task<AdminRecord?> GetAdminAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        return await ReadAdminAsync(conn, forUpdate: false, ct);
    }

    public async Task<LockoutState> GetLockoutAsync(string account, string address, CancellationToken ct)
    {
        LockoutKeys.Validate(account, address);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        return await ReadLockoutAsync(conn, account, address, forUpdate: false, ct);
    }

    public async Task<LockoutState> RecordFailedSignInAsync(
        LockoutRules rules, string account, string address, DateTimeOffset now, CancellationToken ct)
    {
        LockoutKeys.Validate(account, address);
        now = StoreTime.Truncate(now);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Both rows exist before they are locked; the shop-wide row first, in the same order as the
        // FOR UPDATE below, so concurrent failures never deadlock.
        await ExecuteAsync(conn, """
            INSERT INTO admin_lockouts (account, address) VALUES ('*', '*'), (@account, @address)
            ON CONFLICT (account, address) DO NOTHING
            """, ct, ("account", account), ("address", address));
        var current = await ReadLockoutAsync(conn, account, address, forUpdate: true, ct);
        var next = current.ApplyFailure(rules, now);
        await WriteScopeAsync(conn, account, address, next.Scope, ct);
        await WriteScopeAsync(conn, LockoutKeys.ShopWide, LockoutKeys.ShopWide, next.ShopWide, ct);

        // Rows whose window and lock are both over no longer matter.
        var retention = rules.PerAccountAddress.Retention > rules.ShopWide.Retention
            ? rules.PerAccountAddress.Retention
            : rules.ShopWide.Retention;
        await ExecuteAsync(conn, """
            DELETE FROM admin_lockouts
            WHERE coalesce(locked_until, '-infinity') <= @now
              AND coalesce(failed_window_start, '-infinity') <= @stale
              AND NOT (account = @account AND address = @address) AND account <> '*'
            """, ct, ("now", Time(now)), ("stale", Time(now - retention)), ("account", account), ("address", address));
        await tx.CommitAsync(ct);
        return next;
    }

    public async Task ResetFailedSignInsAsync(string account, string address, CancellationToken ct)
    {
        LockoutKeys.Validate(account, address);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await ExecuteAsync(conn, "DELETE FROM admin_lockouts WHERE account = @account AND address = @address", ct,
            ("account", account), ("address", address));
    }

    private static async Task<LockoutState> ReadLockoutAsync(
        NpgsqlConnection conn, string account, string address, bool forUpdate, CancellationToken ct)
    {
        await using var cmd = Command(conn, $"""
            SELECT {LockoutColumns} FROM admin_lockouts
            WHERE (account = @account AND address = @address) OR (account = '*' AND address = '*')
            ORDER BY account COLLATE "C", address COLLATE "C"
            """ + (forUpdate ? " FOR UPDATE" : ""), ("account", account), ("address", address));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var state = LockoutState.Empty;
        while (await reader.ReadAsync(ct))
        {
            var scope = new LockoutScope(reader.GetInt32(2), NullableTime(reader, 3), NullableTime(reader, 4));
            state = reader.GetString(0) == LockoutKeys.ShopWide && reader.GetString(1) == LockoutKeys.ShopWide
                ? state with { ShopWide = scope }
                : state with { Scope = scope };
        }

        return state;
    }

    private static Task<int> WriteScopeAsync(
        NpgsqlConnection conn, string account, string address, LockoutScope scope, CancellationToken ct) =>
        ExecuteAsync(conn, """
            UPDATE admin_lockouts SET failed_count = @count, failed_window_start = @start, locked_until = @locked
            WHERE account = @account AND address = @address
            """, ct, ("count", scope.FailedCount), ("start", Time(scope.FailedWindowStart)),
            ("locked", Time(scope.LockedUntil)), ("account", account), ("address", address));

    public async Task<long> SetAdminPasswordAsync(string passwordHash, DateTimeOffset changedAt, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, """
            UPDATE admin SET password_hash = @hash, initial = false, changed_at = @at,
                session_version = session_version + 1
            WHERE id = 1 RETURNING session_version
            """, ("hash", passwordHash), ("at", StoreTime.Truncate(changedAt)));
        return await cmd.ExecuteScalarAsync(ct) as long? ?? throw new InvalidOperationException("The admin record is missing.");
    }

    public async Task<long> BumpSessionVersionAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn,
            "UPDATE admin SET session_version = session_version + 1 WHERE id = 1 RETURNING session_version");
        return await cmd.ExecuteScalarAsync(ct) as long? ?? throw new InvalidOperationException("The admin record is missing.");
    }

    public async Task<IReadOnlyList<DataProtectionKey>> GetDataProtectionKeysAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = Command(conn, "SELECT name, xml FROM dp_keys ORDER BY name");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var keys = new List<DataProtectionKey>();
        while (await reader.ReadAsync(ct))
        {
            keys.Add(new DataProtectionKey(reader.GetString(0), reader.GetString(1)));
        }

        return keys;
    }

    public async Task StoreDataProtectionKeyAsync(string name, string xml, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await ExecuteAsync(conn,
            "INSERT INTO dp_keys (name, xml) VALUES (@name, @xml) ON CONFLICT (name) DO UPDATE SET xml = @xml", ct,
            ("name", name), ("xml", xml));
    }

    /// <summary>Embedded <c>Scripts/NNN_*.sql</c>, ordered by number.</summary>
    private static IEnumerable<(int Version, string Sql)> Scripts()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("pg/", StringComparison.Ordinal))
            .Select(n =>
            {
                using var stream = assembly.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                var version = int.Parse(n.AsSpan(3, 3), CultureInfo.InvariantCulture);
                return (version, reader.ReadToEnd());
            })
            .OrderBy(s => s.version);
    }

    private static async Task<AdminRecord?> ReadAdminAsync(NpgsqlConnection conn, bool forUpdate, CancellationToken ct)
    {
        var sql = $"SELECT {AdminColumns} FROM admin WHERE id = 1" + (forUpdate ? " FOR UPDATE" : "");
        await using var cmd = Command(conn, sql);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new AdminRecord(
            reader.GetString(0),
            reader.GetBoolean(1),
            NullableTime(reader, 2),
            reader.GetInt64(3));
    }

    private static (string, object?)[] AdminParameters(AdminRecord a) =>
    [
        ("hash", a.PasswordHash), ("initial", a.Initial), ("changed", Time(a.ChangedAt)),
        ("version", a.SessionVersion),
    ];

    private static Item ReadItem(DbDataReader r) => new(
        r.GetGuid(0),
        r.GetString(1),
        r.GetInt32(2),
        r.GetInt64(3),
        r.GetFieldValue<DateTimeOffset>(4),
        r.GetFieldValue<DateTimeOffset>(5));

    private static DateTimeOffset? NullableTime(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);

    /// <summary>Escapes <c>\</c>, <c>%</c> and <c>_</c> for <c>LIKE ... ESCAPE '\'</c>.</summary>
    internal static string EscapeLike(string text) => text
        .Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace("%", @"\%", StringComparison.Ordinal)
        .Replace("_", @"\_", StringComparison.Ordinal);

    private static NpgsqlParameter Text(string? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Time(DateTimeOffset? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = value is { } v ? StoreTime.Truncate(v) : DBNull.Value };

    private static NpgsqlParameter Jsonb<T>(T value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(value, Json) };

    private static NpgsqlCommand Command(NpgsqlConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            if (value is NpgsqlParameter p)
            {
                p.ParameterName = name;
                cmd.Parameters.Add(p);
            }
            else
            {
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
        }

        return cmd;
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection conn, string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var cmd = Command(conn, sql, parameters);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
