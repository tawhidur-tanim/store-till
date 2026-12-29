using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>
/// The till's own SQLite file. Every sale is saved here first and stays until head office confirms it,
/// so closing the app or losing the network does not lose a sale.
/// </summary>
public class LocalSales : ILocalSales
{
    private readonly string _connection;

    public LocalSales(string path)
    {
        _connection = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ConnectionString;
        Execute("""
            create table if not exists products (barcode text primary key, json text not null);
            create table if not exists staff (number integer primary key, json text not null);
            create table if not exists wrong_pins (number integer primary key, json text not null);
            create table if not exists sales (
                number   integer primary key autoincrement,
                id       text not null unique,
                json     text not null,
                state    text not null default 'Waiting',
                problem  text null);
            create index if not exists sales_state on sales (state, number);
            create index if not exists sales_day on sales (json_extract(json, '$.TradingDay'));
            create index if not exists sales_refunds on sales (number) where json_extract(json, '$.RefundOf') is not null;
            """);
    }

    /// <summary>Returns the sale with its receipt number.</summary>
    public Sale Save(Sale sale) => SaveAll([sale])[0];

    public List<Sale> SaveAll(IEnumerable<Sale> sales)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var last = Command(db, "select coalesce(max(number), 0) from sales", []);
        var number = Convert.ToInt32(last.ExecuteScalar(), CultureInfo.InvariantCulture);
        var saved = sales.Select(s => s with { Receipt = ++number }).ToList();
        foreach (var sale in saved)
            Run(db, "insert into sales (number, id, json) values ($number, $id, $json)",
                ("$number", sale.Receipt!), ("$id", sale.Id.ToString()), ("$json", JsonSerializer.Serialize(sale)));
        transaction.Commit();
        return saved;
    }

    /// <summary>The newest sale or refund. Ones saved before receipts had numbers get theirs here.</summary>
    public Sale? Last()
    {
        using var db = Open();
        using var command = Command(db, "select number, json from sales order by number desc limit 1", []);
        using var reader = command.ExecuteReader();
        return reader.Read() ? JsonSerializer.Deserialize<Sale>(reader.GetString(1))! with { Receipt = reader.GetInt32(0) } : null;
    }

    /// <summary>Oldest first.</summary>
    public List<Sale> Waiting(int most) =>
        Query("select json from sales where state = 'Waiting' order by number limit $most", ("$most", most)).ConvertAll(j => JsonSerializer.Deserialize<Sale>(j)!);

    /// <summary>
    /// Sales since that day and every refund, newest first. A wrong clock can date a refund long before its sale.
    /// Refused refunds stay in, because the customer already has the money.
    /// </summary>
    public List<Sale> Recent(DateOnly since) =>
        // Written as two lists, so that each one uses its index. With "or", every sale the till ever made is read.
        Query("""
            select json from sales
            where number in (select number from sales where json_extract(json, '$.RefundOf') is not null
                             union all
                             select number from sales where json_extract(json, '$.TradingDay') >= $since and state <> 'Refused')
            order by number desc
            """, ("$since", since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).ConvertAll(j => JsonSerializer.Deserialize<Sale>(j)!);

    public void Mark(IEnumerable<SaleReply> replies)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        foreach (var reply in replies)
            Run(db, "update sales set state = $state, problem = $problem where id = $id", ("$id", reply.Id.ToString()),
                ("$state", reply.IsKept ? "Uploaded" : "Refused"), ("$problem", reply.Result is SaleResult.Stored or SaleResult.AlreadyStored ? DBNull.Value : reply.Problem ?? reply.Result.ToString()));
        transaction.Commit();
    }

    public int Count(SaleState state) =>
        int.Parse(Query("select cast(count(*) as text) from sales where state = $state", ("$state", state.ToString()))[0], CultureInfo.InvariantCulture);

    public bool AnyRefused(DateOnly day) =>
        Query("select id from sales where state = 'Refused' and json_extract(json, '$.TradingDay') = $day limit 1",
            ("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Count > 0;

    public Product? Find(string barcode) =>
        Query("select json from products where barcode = $barcode", ("$barcode", barcode))
            .Select(j => JsonSerializer.Deserialize<Product>(j)).FirstOrDefault();

    /// <summary>What this till has sold most of since that day, filled up with other products by name.</summary>
    public List<Product> BestSellers(DateOnly since, int most) =>
        Query("""
            select p.json
            from products as p
            left join (select sold.barcode, sold.quantity
                       from (select json_extract(line.value, '$.Barcode') as barcode, sum(json_extract(line.value, '$.Quantity')) as quantity
                             from (select json from sales order by number desc limit 5000) as s, json_each(s.json, '$.Lines') as line
                             where json_extract(s.json, '$.RefundOf') is null and json_extract(s.json, '$.TradingDay') >= $since
                             group by 1) as sold
                       join products as named on named.barcode = sold.barcode
                       order by sold.quantity desc, json_extract(named.json, '$.Name')
                       limit $most) as sold on sold.barcode = p.barcode
            order by sold.quantity desc, json_extract(p.json, '$.Name')
            limit $most
            """, ("$since", since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$most", most)).ConvertAll(j => JsonSerializer.Deserialize<Product>(j)!);

    /// <summary>Products with that in their name.</summary>
    public List<Product> Search(string part, int most)
    {
        // So that % and _ are looked for like any other letter.
        var like = part.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
        return Query("""
            select json from products
            where json_extract(json, '$.Name') like $like escape '\'
            order by json_extract(json, '$.Name')
            limit $most
            """, ("$like", $"%{like}%"), ("$most", most)).ConvertAll(j => JsonSerializer.Deserialize<Product>(j)!);
    }

    public void ReplaceProducts(IEnumerable<Product> products)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Run(db, "delete from products");
        foreach (var product in products)
            Run(db, "insert into products values ($barcode, $json)", ("$barcode", product.Barcode), ("$json", JsonSerializer.Serialize(product)));
        transaction.Commit();
    }

    public bool HasStaff() => Query("select json from staff limit 1").Count > 0;

    public StaffMember? FindStaff(int number) =>
        Query("select json from staff where number = $number", ("$number", number))
            .Select(j => JsonSerializer.Deserialize<StaffMember>(j)).FirstOrDefault();

    /// <summary>Anyone who isn't on the new list can't sign in any more.</summary>
    public void ReplaceStaff(IEnumerable<StaffMember> staff)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Run(db, "delete from staff");
        foreach (var person in staff)
            Run(db, "insert into staff values ($number, $json)", ("$number", person.Number), ("$json", JsonSerializer.Serialize(person)));
        transaction.Commit();
    }

    public WrongPins? WrongPins(int number) =>
        Query("select json from wrong_pins where number = $number", ("$number", number))
            .Select(j => JsonSerializer.Deserialize<WrongPins>(j)).FirstOrDefault();

    public void SaveWrongPins(int number, WrongPins? wrong)
    {
        if (wrong is null)
            Execute("delete from wrong_pins where number = $number", ("$number", number));
        else
            Execute("insert or replace into wrong_pins values ($number, $json)", ("$number", number), ("$json", JsonSerializer.Serialize(wrong)));
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        db.Open();
        return db;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var db = Open();
        Run(db, sql, parameters);
    }

    private static void Run(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(db, sql, parameters);
        command.ExecuteNonQuery();
    }

    private List<string> Query(string sql, params (string Name, object Value)[] parameters)
    {
        using var db = Open();
        using var command = Command(db, sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
