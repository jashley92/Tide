using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Tide.Application.Abstractions;
using Tide.Application.Actions;
using Tide.Application.Articles;
using Tide.Application.Briefs;
using Tide.Application.Content;
using Tide.Application.Distribution;
using Tide.Application.Files;
using Tide.Application.Intake;
using Tide.Application.Metrics;
using Tide.Application.Org;
using Tide.Application.Rotation;
using Tide.Application.Scorecard;
using Tide.Application.Security;
using Tide.Application.Settings;
using Tide.Domain.Enums;
using Tide.Infrastructure.Persistence;

namespace Tide.IntegrationTests;

/// <summary>A signed-in user with the given roles' permissions.</summary>
public sealed class FakeUser(params AppRole[] roles) : ICurrentUser
{
    public bool IsAuthenticated { get; set; } = true;
    public string UserId { get; set; } = "S-1-5-21-TEST-1";
    public string DisplayName { get; set; } = "Test Analyst";
    public string? UserPrincipalName => "test@example.com";
    public string? Email { get; set; } = "test@example.com";
    public IReadOnlySet<AppRole> Roles { get; set; } = roles.ToHashSet();
    public IReadOnlySet<Permission> Permissions => Application.Security.RoleDefinitions.PermissionsFor(Roles);
    public bool Has(Permission permission) => Permissions.Contains(permission);
    public IReadOnlyCollection<Guid> TokenTeams { get; set; } = [];
}

/// <summary>Records what would have been emailed, and answers with <see cref="Result"/>.</summary>
public sealed class FakeEmailSender : IEmailSender
{
    public List<OutgoingEmail> Sent { get; } = [];
    public bool Enabled { get; set; } = true;
    public EmailSendResult Result { get; set; } = new(EmailSendStatus.Sent);

    /// <summary>A fault to throw instead of sending this email (null sends it).</summary>
    public Func<OutgoingEmail, Exception?>? Fault { get; set; }

    public Task<EmailSendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        if (Fault?.Invoke(email) is { } fault) throw fault;
        lock (Sent) Sent.Add(email);   // sends can overlap in a test of concurrent decisions
        return Task.FromResult(Result);
    }
}

/// <summary>Holds each email at the relay until <see cref="Release"/> is set, for a test of what happens while a send is out.</summary>
public sealed class HeldEmailSender : IEmailSender
{
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;
    public int Calls => _calls;
    public bool Enabled => true;

    public async Task<EmailSendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);
        Reached.TrySetResult();
        await Release.Task;
        return new EmailSendResult(EmailSendStatus.Sent);
    }
}

/// <summary>A relay that faults mid-send, so whether the email went is unknown.</summary>
public sealed class ThrowingEmailSender : IEmailSender
{
    public bool Enabled => true;
    public Task<EmailSendResult> SendAsync(OutgoingEmail email, CancellationToken ct = default) => throw new ObjectDisposedException("SmtpClient");
}

/// <summary>A host whose content root is the temp folder.</summary>
public sealed class TestHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Test";
    public string ApplicationName { get; set; } = "Tide";
    public string ContentRootPath { get; set; } = Path.GetTempPath();
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
}

/// <summary>Answers GETs from a table of canned responses (by address prefix) and records what was asked.</summary>
public sealed class FakeHttp : IOutboundHttp
{
    public Dictionary<string, HttpFetch> Responses { get; } = [];
    public List<(string Url, OutboundRequest? Request)> Requests { get; } = [];

    /// <summary>Addresses whose fetch throws, as a fault the client didn't turn into a result would.</summary>
    public Dictionary<string, Exception> Throws { get; } = [];

    public void Set(string url, string body, string? etag = null) =>
        Responses[url] = new HttpFetch(FetchStatus.Ok, System.Text.Encoding.UTF8.GetBytes(body), etag);

    /// <summary>Run once, while the next fetch is under way, for a test of something that happens meanwhile.</summary>
    public Func<Task>? During { get; set; }

    /// <summary>Answers given in turn for an address (by prefix), before <see cref="Responses"/>: a server that fails, then answers.</summary>
    public Dictionary<string, Queue<HttpFetch>> Sequences { get; } = [];

    public void Then(string url, params HttpFetch[] answers) => Sequences[url] = new(answers);

    /// <summary>Addresses (by prefix) whose fetch waits for the task first: a server that's slow to answer.</summary>
    public Dictionary<string, Task> Holds { get; } = [];

    public Task<HttpFetch> GetAsync(string url, OutboundRequest? request = null, CancellationToken ct = default)
    {
        if (During is { } during)
        {
            During = null;
            return AfterAsync(during, url, request, ct);
        }
        lock (Requests) Requests.Add((url, request));
        if (Throws.TryGetValue(url, out var fault)) throw fault;
        if (Holds.Where(h => url.StartsWith(h.Key, StringComparison.Ordinal)).Select(h => h.Value).FirstOrDefault() is { } hold)
            return HeldAsync(hold, url, ct);
        return Task.FromResult(Answer(url));
    }

    private async Task<HttpFetch> HeldAsync(Task hold, string url, CancellationToken ct)
    {
        await hold.WaitAsync(ct);
        return Answer(url);
    }

    private HttpFetch Answer(string url)
    {
        lock (Sequences)
        {
            var queue = Sequences.Where(s => url.StartsWith(s.Key, StringComparison.Ordinal) && s.Value.Count > 0).OrderByDescending(s => s.Key.Length).Select(s => s.Value).FirstOrDefault();
            if (queue is not null) return queue.Dequeue();
        }
        var hit = Responses.Where(r => url.StartsWith(r.Key, StringComparison.Ordinal)).OrderByDescending(r => r.Key.Length).Select(r => r.Value).FirstOrDefault();
        return hit ?? new HttpFetch(FetchStatus.Failed, Error: "No canned response for " + url);
    }

    private async Task<HttpFetch> AfterAsync(Func<Task> during, string url, OutboundRequest? request, CancellationToken ct)
    {
        await during();
        return await GetAsync(url, request, ct);
    }
}

/// <summary>"Protects" a secret reversibly, so a test can sign as the receiver would.</summary>
public sealed class FakeSecrets : Tide.Application.Abstractions.ISecretProtector
{
    // Under a purpose, as the real one: a value protected for one purpose doesn't open under another.
    public string Protect(string purpose, string secret) => $"p:{purpose}:{secret}";

    public string? Unprotect(string purpose, string protectedSecret) =>
        protectedSecret.StartsWith($"p:{purpose}:", StringComparison.Ordinal) ? protectedSecret[(purpose.Length + 3)..] : null;
}

/// <summary>Records each webhook post and answers with <see cref="Status"/>.</summary>
public sealed class FakeWebhookPoster : Tide.Application.Api.IWebhookPoster
{
    public int Status { get; set; } = 200;
    public List<(string Url, string Body, IReadOnlyDictionary<string, string> Headers)> Posted { get; } = [];

    /// <summary>Run while a post is with the receiver, for a test of something that happens during a run.</summary>
    public Func<Task>? During { get; set; }

    public async Task<(int? Status, string? Error)> PostAsync(string url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default)
    {
        Posted.Add((url, body, headers));
        if (During is { } during) await during();
        return (Status, Status is >= 200 and < 300 ? null : $"The address answered {Status}.");
    }
}

/// <summary>An AI provider that answers with what a test gives it, and records what it was asked.</summary>
public sealed class FakeAssistant : Tide.Application.Assist.IThreatIntelAssistant
{
    public bool Configured { get; set; } = true;
    public string Provider { get; set; } = Tide.Application.Assist.AiOptions.AzureOpenAI;
    public string Model { get; set; } = "fake-model";
    public bool SearchesWeb { get; set; } = true;
    public string Name { get; set; } = "Fake model";

    /// <summary>On our network unless a test says otherwise, so its ceiling is <c>Ai:MaxTlp</c> alone, as before epic 17.</summary>
    public bool OnOurNetwork { get; set; } = true;

    public Tide.Domain.Enums.TlpLevel? MaxTlp { get; set; }

    /// <summary>The next answer's JSON; null answers with <see cref="Error"/>.</summary>
    public string? Json { get; set; } = "{}";
    public string Error { get; set; } = "The provider failed.";

    /// <summary>What a web lookup finds; null finds nothing.</summary>
    public string? Found { get; set; }

    public List<Tide.Application.Assist.AssistRequest> Asked { get; } = [];
    public List<string> LookedUp { get; } = [];

    /// <summary>What an answer waits for first: a model that takes its time.</summary>
    public Task Hold { get; set; } = Task.CompletedTask;

    public async Task<Tide.Application.Assist.AssistAnswer> AnswerAsync(Tide.Application.Assist.AssistRequest request, CancellationToken ct = default)
    {
        Asked.Add(request);
        await Hold.WaitAsync(ct);
        return Json is null ? new Tide.Application.Assist.AssistAnswer(null, Error) : new Tide.Application.Assist.AssistAnswer(Json);
    }

    public Task<Tide.Application.Assist.FoundArticle> FindArticleAsync(string url, string? title, CancellationToken ct = default)
    {
        LookedUp.Add(url);
        return Task.FromResult(new Tide.Application.Assist.FoundArticle(Found, Found is null ? "not found" : null));
    }
}

/// <summary>Files kept in memory.</summary>
public sealed class MemoryFileStore : IFileStore
{
    public Dictionary<Guid, byte[]> Files { get; } = [];

    public async Task WriteAsync(Guid id, Stream content, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        Files[id] = ms.ToArray();
    }

    public Stream? OpenRead(Guid id) => Files.TryGetValue(id, out var b) ? new MemoryStream(b) : null;

    /// <summary>Files whose delete fails, as a file open elsewhere does on disk.</summary>
    public HashSet<Guid> InUse { get; } = [];

    public bool Delete(Guid id)
    {
        if (InUse.Contains(id)) return false;
        Files.Remove(id);
        return true;
    }

    /// <summary>When each file was written, for the stored-file check; files written by WriteAsync are a day old.</summary>
    public Dictionary<Guid, DateTimeOffset> Written { get; } = [];

    public IEnumerable<(Guid Id, DateTimeOffset WrittenAtUtc)> List() =>
        Files.Keys.Select(id => (id, Written.TryGetValue(id, out var at) ? at : DateTimeOffset.UtcNow.AddDays(-1))).ToList();
}

/// <summary>
/// An in-memory SQLite database with the real model and migrations, and the application services wired to it as the
/// app wires them (a short-lived context per operation, the audit interceptor on each). A test of code whose queries
/// SQL Server could run differently (ordering, dates, case, bulk updates) takes its provider as a theory row from
/// <see cref="Providers"/> and passes it in: on <see cref="SqlServer"/> it gets a throwaway database of its own on the
/// server <c>TIDE_TEST_SQL</c> names, dropped afterwards. Without a server it runs once, on SQLite, and never passes
/// vacuously as "SQL Server". Run the SQL Server rows alone with <c>--filter "DisplayName~SqlServer"</c>.
/// </summary>
public sealed class TestDb : IAppDbContextFactory, IDisposable
{
    public const string Sqlite = "Sqlite";
    public const string SqlServer = "SqlServer";

    /// <summary>The providers to run on: SQLite always, SQL Server when a server is configured.</summary>
    public static TheoryData<string> Providers
    {
        get
        {
            var rows = new TheoryData<string> { Sqlite };
            if (SqlServerFactAttribute.Server is not null) rows.Add(SqlServer);
            return rows;
        }
    }

    // On SQLite the database lives as long as this connection is open. Shared, every context uses it; per context, it only
    // keeps a named in-memory database alive, and each context opens its own connection to it. Null on SQL Server.
    private readonly SqliteConnection? _connection;
    private readonly string? _perContext;
    private readonly DbContextOptions<AppDbContext> _options;

    // This test's own SQL Server database; null on SQLite.
    private readonly string? _sqlServer;

    // How it was made, for On to make another the same way.
    private readonly bool _retrying;
    private readonly bool _connectionPerContext;

    public FakeUser User { get; } = new(AppRole.Analyst);
    public MemoryFileStore Store { get; } = new();

    /// <summary>What saves tell open pages, as the app's change interceptor publishes it.</summary>
    public ChangeFeed Feed { get; } = new();
    public ChangeOrigin Origin { get; } = new();

    /// <summary>The security events written (roadmap 22.3), as the app's log writes them; <see cref="SecurityEvents"/> writes here.</summary>
    public RecordedSecurityEvents SecurityEventSink { get; } = new();

    public SecurityEventLog SecurityEvents => _securityEvents ??= new(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, [SecurityEventSink]);
    private SecurityEventLog? _securityEvents;

    /// <param name="retrying">False for a test that opens transactions itself to exercise the interceptors.</param>
    /// <param name="connectionPerContext">
    /// True for a test that runs services at the same moment: a SQLite connection isn't safe to use from two threads, so
    /// shared it fails at random under load ("unable to delete/modify user-function due to active statements"), where
    /// production's contexts each have their own.
    /// </param>
    /// <param name="provider">
    /// <see cref="Sqlite"/>, migrated as the app's development database is; or <see cref="SqlServer"/>, its schema made from
    /// the model (EnsureCreated): the SQL Server migrations are proven by CI applying them, so a test needn't replay them.
    /// Each SQL Server context has its own connection, so <paramref name="connectionPerContext"/> doesn't apply there.
    /// </param>
    /// <param name="time">The clock the organization's day is read from (<see cref="Clock"/>): the system's unless given.</param>
    public TestDb(bool retrying = true, bool connectionPerContext = false, string provider = Sqlite, TimeProvider? time = null)
    {
        Clock = new(Options.Create(new OrgOptions()), time);
        (_retrying, _connectionPerContext) = (retrying, connectionPerContext);
        if (provider == SqlServer) _sqlServer = SqlServerFactAttribute.NewDatabase();
        else if (provider == Sqlite)
        {
            _perContext = connectionPerContext ? $"Data Source=tide-test-{Guid.NewGuid():N};Mode=Memory;Cache=Shared" : null;
            _connection = new SqliteConnection(_perContext ?? "Data Source=:memory:");
            _connection.Open();
        }
        else throw new ArgumentOutOfRangeException(nameof(provider), provider, null);
        // Retrying, as production's SQL Server is (EnableRetryOnFailure): a transaction the code opens itself must then run
        // inside the execution strategy, and one that doesn't fails here as it would there.
        _options = Configure(new DbContextOptionsBuilder<AppDbContext>(), retrying)
            .AddInterceptors(new NoticeInterceptor(User, TimeProvider.System), new AuditInterceptor(User, new RecordTime(this)), new ChangeInterceptor(Feed, User, Origin), new SecurityEventInterceptor(SecurityEvents, User), new SearchDirtyInterceptor(), new HookInterceptor(this), new ColumnLengthCheck(), Commands, Held)
            .Options;
        if (_connection is not null)
        {
            lock (MigratedSqlite) MigratedSqlite.Value.BackupDatabase(_connection);
            return;
        }
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    // The SQLite schema, migrated once per run and copied into each test's database (SQLite's backup API copies the
    // tables, the migrations history and any rows the migrations insert). Replaying every migration for each test was
    // most of what a service test cost. The copy is the migrated database itself, so a test still runs on exactly the
    // schema the real migrations make. Locked, because a SqliteConnection isn't safe to use from two threads.
    private static readonly Lazy<SqliteConnection> MigratedSqlite = new(() =>
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        db.Database.Migrate();
        return connection;
    });

    /// <summary>
    /// The database for a provider theory's row, in place of a test class's default (SQLite) one: on <see cref="Sqlite"/>
    /// this one; otherwise a new one on that provider, made as this one was and signed in as the same user, and this one
    /// disposed. Call it first, before anything is written: <c>_db = _db.On(provider);</c>
    /// </summary>
    public TestDb On(string provider)
    {
        if (provider == Sqlite && _sqlServer is null) return this;
        var db = new TestDb(_retrying, _connectionPerContext, provider);
        (db.User.UserId, db.User.DisplayName, db.User.Roles, db.User.IsAuthenticated) = (User.UserId, User.DisplayName, User.Roles, User.IsAuthenticated);
        Dispose();
        return db;
    }

    /// <summary>Every SQL command the services run, for a test that counts queries or reads their text.</summary>
    public CommandLog Commands { get; } = new();

    /// <summary>A read a test holds until it releases it, for a newer load to overtake.</summary>
    public HeldReads Held { get; } = new();

    /// <summary>A context with no audit or change interceptors, for seeding a lot of rows quickly.</summary>
    public AppDbContext PlainContext() => new(Configure(new DbContextOptionsBuilder<AppDbContext>(), retrying: false).Options);

    private DbContextOptionsBuilder<AppDbContext> Configure(DbContextOptionsBuilder<AppDbContext> b, bool retrying)
    {
        // A First or FirstOrDefault with neither a filter nor an order, or a Skip or Take with no order, picks any rows (SQL
        // Server promises none): EF only warns of them, in the server's log, so a test that reads one fails instead.
        b.ConfigureWarnings(w => w.Throw(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.FirstWithoutOrderByAndFilterWarning,
            Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.RowLimitingOperationWithoutOrderByWarning));
        if (_sqlServer is { } sql)
            return b.UseSqlServer(sql, o => { if (retrying) o.ExecutionStrategy(d => new RetryingStrategy(d)); });
        return _perContext is { } cs
            ? b.UseSqlite(cs, o => { if (retrying) o.ExecutionStrategy(d => new RetryingStrategy(d)); })
            : b.UseSqlite(_connection!, o => { if (retrying) o.ExecutionStrategy(d => new RetryingStrategy(d)); });
    }

    public sealed class CommandLog : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor, Microsoft.EntityFrameworkCore.Diagnostics.ISaveChangesInterceptor
    {
        private readonly List<string> _sql = [];

        private int _count, _reads, _saves, _writes, _parameters, _maxParameters, _rows;

        /// <summary>The queries and scalars since the last <see cref="Reset"/>, a save's batches among them (a batch that
        /// returns the generated values is run as a query).</summary>
        public int Count => _count;

        /// <summary>The round trips that read since the last <see cref="Reset"/>: queries and scalars, not a save's batches.
        /// A query per row grows this with the data.</summary>
        public int Reads => _reads;

        /// <summary>The SaveChanges calls since the last <see cref="Reset"/>: a save per row grows this with the data.</summary>
        public int Saves => _saves;

        /// <summary>The commands that wrote since the last <see cref="Reset"/>: a save's batches, ExecuteUpdate, ExecuteDelete
        /// and raw SQL. SQLite sends a save a row at a time and SQL Server batches it, so this is about the rows written on
        /// SQLite and fewer on SQL Server; <see cref="Saves"/> is the number that means the same on both.</summary>
        public int Writes => _writes;

        /// <summary>The parameters sent with every command since the last <see cref="Reset"/>, and the most any one
        /// carried: an IN list built from a collection grows the second with the data.</summary>
        public int Parameters => _parameters;
        public int MaxParameters => _maxParameters;

        /// <summary>The rows the client read back since the last <see cref="Reset"/>: a page that reads a whole table to
        /// show fifty of it grows this with the data.</summary>
        public int Rows => _rows;

        /// <summary>The commands since the last <see cref="Reset"/>, when <see cref="Record"/> is on.</summary>
        public IReadOnlyList<string> Sql { get { lock (_sql) return _sql.ToList(); } }

        public bool Record { get; set; }

        public void Reset()
        {
            (_count, _reads, _saves, _writes, _parameters, _maxParameters, _rows) = (0, 0, 0, 0, 0, 0, 0);
            lock (_sql) _sql.Clear();
        }

        private (Func<string, bool> Matches, Action Run)? _before;

        /// <summary>Runs <paramref name="hook"/> once, just before the next command whose text <paramref name="matches"/>,
        /// for a test that needs a colleague's change to land between a service's read and its write (a race).</summary>
        public void Before(Func<string, bool> matches, Action hook) => _before = (matches, hook);

        private void Note(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, bool nonQuery = false)
        {
            var save = eventData.CommandSource == Microsoft.EntityFrameworkCore.Diagnostics.CommandSource.SaveChanges;
            if (!nonQuery) Interlocked.Increment(ref _count);
            if (nonQuery || save) Interlocked.Increment(ref _writes);
            else Interlocked.Increment(ref _reads);
            Interlocked.Add(ref _parameters, command.Parameters.Count);
            int max;
            while (command.Parameters.Count > (max = _maxParameters) && Interlocked.CompareExchange(ref _maxParameters, command.Parameters.Count, max) != max) { }
            if (Record) lock (_sql) _sql.Add(command.CommandText);
            Hook(command);
        }

        private void Hook(System.Data.Common.DbCommand command)
        {
            if (_before is { } before && before.Matches(command.CommandText))
            {
                _before = null;
                before.Run();
            }
        }

        // Counted as writes, apart from Count (the counts tests compare are of queries).
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Note(command, eventData, nonQuery: true);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> NonQueryExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            Note(command, eventData, nonQuery: true);
            return base.NonQueryExecuting(command, eventData, result);
        }

        // Each SaveChanges call, through the save interceptor this log also is.
        public Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> SavingChanges(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            Interlocked.Increment(ref _saves);
            return result;
        }

        public ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _saves);
            return ValueTask.FromResult(result);
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult DataReaderDisposing(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.DataReaderDisposingEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result)
        {
            Interlocked.Add(ref _rows, eventData.ReadCount);
            return base.DataReaderDisposing(command, eventData, result);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Note(command, eventData);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Note(command, eventData);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Note(command, eventData);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> ScalarExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result)
        {
            Note(command, eventData);
            return base.ScalarExecuting(command, eventData, result);
        }
    }

    /// <summary>Runs before each save, for a test that needs something to happen at that exact moment (a race).</summary>
    public Action<DbContext>? BeforeSave { get; set; }

    private sealed class HookInterceptor(TestDb db) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context) db.BeforeSave?.Invoke(context);
            return ValueTask.FromResult(result);
        }
    }

    // SQLite keeps a string of any length, and SQL Server refuses one longer than its column ("String or binary data would
    // be truncated"), so a service that can write past a column passed here and failed in production. Every save is
    // checked against the model's lengths, after the audit and change interceptors have added their rows.
    private sealed class ColumnLengthCheck : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> SavingChanges(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            Check(eventData.Context);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Check(eventData.Context);
            return ValueTask.FromResult(result);
        }

        private static void Check(DbContext? context)
        {
            if (context is null) return;
            foreach (var entry in context.ChangeTracker.Entries())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
                foreach (var p in entry.Properties)
                    if (p.CurrentValue is string s && p.Metadata.GetMaxLength() is { } max && s.Length > max && (entry.State == EntityState.Added || p.IsModified))
                        throw new InvalidOperationException(
                            $"{entry.Metadata.DisplayName()}.{p.Metadata.Name} is {s.Length} characters and its column holds {max}: SQL Server would refuse the save.");
            }
        }
    }

    public AppDbContext Context() => new(_options);

    /// <summary>
    /// Sets an article's earlier free-text "Threat actors" (Article.Actors), as an install from before the adversary
    /// picker replaced the box has it: the editor no longer writes it.
    /// </summary>
    public async Task SetEarlierActorsAsync(Guid articleId, string? actors)
    {
        await using var db = Context();
        var article = await db.Articles.FirstAsync(a => a.Id == articleId);
        article.Actors = actors;
        await db.SaveChangesAsync();
    }

    public Task<IAppDbContext> CreateAsync(CancellationToken ct = default) => Task.FromResult<IAppDbContext>(Context());

    public OrgClock Clock { get; }

    /// <summary>The latest day whose brief can be sent now: today on a business day, else the last business day. A brief
    /// isn't sent before its day, and on a weekend the current brief day is the coming Monday.</summary>
    public DateOnly SendDay => SendDayFor(Clock);

    public static DateOnly SendDayFor(OrgClock clock) =>
        clock.Days.IsWorkingDay(clock.Today) ? clock.Today : clock.Days.Previous(clock.Today);

    /// <summary>The meetings going on, as the services see them (a Visitor's reads go through only from a seat in one).</summary>
    public IMeetingsInProgress? Live { get; set; }

    public ScreenshotService Screenshots() => new(this, User, Store, Options.Create(new FileStoreOptions { MaxImageMB = 1 }), Settings(), Live);

    public ArticleService Articles(IntakeOptions? intake = null) =>
        new(this, User, Screenshots(), Clock, Settings(), new StaticOptionsMonitor<IntakeOptions>(intake ?? new IntakeOptions()));

    public Tide.Application.Notices.NoticeService ForYou(TimeProvider? time = null) => new(this, User, time ?? TimeProvider.System);

    public BriefService Briefs() => new(this, User, Clock, Rotation(), Live);

    public MeetingService Meetings(TimeProvider? time = null) => new(this, User, time ?? TimeProvider.System, Live, Clock, Actions());

    public RotationService Rotation(OrgClock? clock = null) =>
        new(this, User, clock ?? Clock, Email, Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), EmailTemplates, Boundary, Live);

    /// <summary>The organization's email boundary the services check addresses against: example.org (the sending
    /// address's domain) unless a test sets another.</summary>
    public EmailBoundary Boundary { get; set; } = EmailBoundary.Fixed("tide@example.org");

    /// <summary>The email templates saved in Administration, as the app keeps them (the reminders and rotation read it).</summary>
    public EmailTemplateStore EmailTemplates { get; } = new(Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }));

    /// <summary>The standing copies, read again after each save (the service's own).</summary>
    public EmailCopyStore EmailCopies { get; } = new();

    public EmailTemplateService EmailTemplateAdmin(string? from = "tide@example.org") =>
        new(this, User, EmailTemplates, Email, Clock, Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), TimeProvider.System,
            EmailCopies, EmailBoundary.Fixed(from));

    public ScorecardService Scorecard() => new(this, User);

    public MetricsService Metrics() => new(this, User, meetings: Live);

    public Tide.Application.Stack.StackService Stack() => new(this, User, Clock, Live);

    public MetricImportService MetricImports(OrgClock? clock = null) => new(this, User, clock ?? Clock, TimeProvider.System);

    public DistributionSettings Settings() => new(this, User, Options.Create(new DistributionOptions()), Live, Boundary);

    public FakeEmailSender Email { get; } = new();

    public TeamService Teams(ReminderOptions? options = null) =>
        new(this, User, new StaticOptionsMonitor<ReminderOptions>(options ?? ReminderOptions), Boundary, new RecordTime(this));

    /// <summary>When a record is made, a team changed or a preference chosen, for a test whose story is on another day than the one it runs on;
    /// null is now.</summary>
    public DateTimeOffset? RecordedAt { get; set; }

    private sealed class RecordTime(TestDb db) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => db.RecordedAt ?? System.GetUtcNow();
    }

    /// <summary>Changes an internal team's form as Teams &amp; SLA does (opened on the team as it is), and saves it.</summary>
    public async Task EditTeamAsync(Guid id, Action<TeamForm> change)
    {
        var form = TeamForm.From((await Teams().ListAsync(includeRetired: true)).Single(t => t.Id == id));
        change(form);
        await Teams().UpdateAsync(id, form);
    }

    /// <summary>A new P3 action on <paramref name="team"/>, then its due date (and anything else) set straight on its row,
    /// past what the form allows (a date in the past): as saved.</summary>
    public async Task<Domain.Entities.ActionItem> ActionDueAsync(Guid team, string title, DateOnly? due, Action<Domain.Entities.ActionItem>? set = null)
    {
        var number = await Actions().CreateAsync(new ActionForm { Title = title, TeamId = team, Priority = Priority.P3 });
        await using var ctx = Context();
        var row = await ctx.Actions.SingleAsync(x => x.Number == number);
        row.DueDate = due;
        set?.Invoke(row);
        await ctx.SaveChangesAsync();
        return row;
    }

    public SlaSettings Sla() => new(this, User, Options.Create(new SlaOptions()));

    public HuntQueryBuilder Queries() => new(this, User);

    public ActionService Actions(OrgClock? clock = null) => new(this, User, Sla(), clock ?? Clock, Queries(), Screenshots(), Articles(), Live, Notices());

    /// <summary>Hand-offs and splits, telling teams by <see cref="Email"/> with links to tide.example.org.</summary>
    public HandoffService Handoffs() => new(this, User, Clock, Notices());

    public HandoffNotices Notices() => new(Clock, Email, Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), EmailTemplates);

    public PlaybookService Playbooks() => new(this, User);
    public SavedQueryService SavedQueries() => new(this, User);
    public OutreachTemplateService OutreachTemplates() => new(this, User);

    /// <summary>Outreach emails on actions, with the reminder settings given (or <see cref="ReminderOptions"/>) and links to tide.example.org.</summary>
    public OutreachService Outreach(ReminderOptions? options = null, OrgClock? clock = null) =>
        new(this, User, clock ?? Clock, Actions(), Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }),
            new StaticOptionsMonitor<ReminderOptions>(options ?? ReminderOptions));

    public CardRuleService CardRules() => new(this, User);

    public FakeHttp Http { get; } = new();

    public FakeAssistant Ai { get; } = new();

    /// <summary>The one route to <see cref="Ai"/> (or <paramref name="provider"/>, a real one against a fake endpoint),
    /// held to <paramref name="options"/> (or the defaults: GREEN, no grounding).</summary>
    public Tide.Application.Assist.SuggestionPipeline Pipeline(Tide.Application.Assist.AiOptions? options = null,
        Tide.Application.Assist.IThreatIntelAssistant? provider = null) =>
        new(this, [provider ?? Ai], new StaticOptionsMonitor<Tide.Application.Assist.AiOptions>(options ?? new Tide.Application.Assist.AiOptions()));

    public Tide.Application.Assist.AssistService Assist(Tide.Application.Assist.AiOptions? options = null,
        Tide.Application.Assist.IThreatIntelAssistant? provider = null)
    {
        options ??= new Tide.Application.Assist.AiOptions();
        return new(this, User, Pipeline(options, provider), Http, new StaticOptionsMonitor<Tide.Application.Assist.AiOptions>(options), Stack(), Scorecard(),
            new StaticOptionsMonitor<IntakeOptions>(new IntakeOptions()), Settings());
    }

    public Tide.Application.Assist.ProseAssistService ProseAssist(Tide.Application.Assist.AiOptions? options = null)
    {
        options ??= new Tide.Application.Assist.AiOptions();
        return new(this, User, Pipeline(options), new StaticOptionsMonitor<Tide.Application.Assist.AiOptions>(options), Reports(), Settings());
    }

    public IntakeService Intake(IntakeOptions? options = null, TimeProvider? time = null, IOutboundHttp? http = null) =>
        new(this, User, http ?? Http, Articles(), new StaticOptionsMonitor<IntakeOptions>(options ?? new IntakeOptions { Enabled = true, MinPollMinutes = 5 }),
            time ?? TimeProvider.System, polls: Polls);

    /// <summary>The sources being polled, shared by every <see cref="Intake"/> as the app's singleton is.</summary>
    public SourcePollGuard Polls { get; } = new();

    public Tide.Application.Api.ApiTokenService ApiTokens(TimeProvider? time = null) => new(this, User, time ?? TimeProvider.System, SecurityEvents);

    public FakeWebhookPoster Posts { get; } = new();

    public Tide.Application.Api.WebhookService Webhooks(TimeProvider? time = null, OrgClock? clock = null) =>
        new(this, User, new FakeSecrets(), Posts, clock ?? Clock, Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), time ?? TimeProvider.System,
            Settings(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Tide.Application.Api.WebhookService>.Instance);

    public Tide.Application.Adversaries.AdversaryService Adversaries() => new(this, User, Clock, Http);

    public Tide.Application.Api.ApiService Api() => new(this, User, Settings(), Actions(), Stack(), Metrics(), Intake(), ActionFiles());

    /// <summary>The files on actions, with the limits the comments use (1 MB for an image, 25 MB for any file) and the zip setting given.</summary>
    public ActionFileService ActionFiles(ZipDownloads zip = ZipDownloads.RiskyOnly) =>
        new(this, User, Store, new StaticOptionsMonitor<FileStoreOptions>(new FileStoreOptions { MaxImageMB = 1, MaxEvidenceMB = 2, ZipDownloads = zip }));

    public ReadingService Reading(IntakeOptions? options = null, TimeProvider? time = null, IOutboundHttp? http = null) =>
        new(this, User, http ?? Http, new StaticOptionsMonitor<IntakeOptions>(options ?? new IntakeOptions()), time ?? TimeProvider.System);

    public CveService Cves(CveOptions? options = null, TimeProvider? time = null) =>
        new(this, User, Http, new StaticOptionsMonitor<CveOptions>(options ?? new CveOptions { Enabled = true, NvdDelayMs = 0 }),
            time ?? TimeProvider.System, CveLog, Live);

    /// <summary>The CVE runs, shared by every <see cref="Cves"/> as the app's singleton is.</summary>
    public CveRunLog CveLog { get; } = new();

    public StoryService Stories() => new(this, User);

    public StoryArticleService StoryArticles() => new(this, User, Articles(), Stories(), Stack());

    public Tide.Application.Search.SearchService Search() => new(this, User);

    public Tide.Application.Trends.TrendsService Trends() => new(this, User, Clock);

    public Tide.Application.Trends.ReportService Reports() => new(Trends(), Metrics(), Clock, this, User);
    public Tide.Application.Trends.TeamScorecardService TeamScorecard(OrgClock? clock = null) => new(this, User, clock ?? Clock);
    public Tide.Application.Trends.BriefTimelinessService Timeliness(OrgClock? clock = null) =>
        new(this, User, clock ?? Clock, Rotation(clock), Settings(), new StaticOptionsMonitor<DistributionOptions>(DistributionOptions));

    public Tide.Application.Assist.AiQualityService AiQuality() => new(this, User, Clock);

    public Tide.Application.Exports.ExportService Exports() => new(this, User);

    public Tide.Application.Search.RelatedService Related(OrgClock? clock = null) => new(this, User, clock ?? Clock);

    /// <summary>The reminder settings an administrator saved, as the notification choices read them.</summary>
    public ReminderOptions ReminderOptions { get; } = new();

    public Tide.Application.Preferences.UserPreferenceService Preferences() => new(this, User, new RecordTime(this));
    public Tide.Application.Preferences.SavedViewService SavedViews() => new(this, User, TimeProvider.System);

    public Tide.Application.Preferences.NotificationPreferenceService NotificationPrefs(ReminderOptions? options = null) =>
        new(this, User, Preferences(), new StaticOptionsMonitor<ReminderOptions>(options ?? ReminderOptions));

    public ReminderService Reminders(ReminderOptions? options = null, OrgClock? clock = null, ReminderLog? log = null, IEmailSender? sender = null) =>
        new(this, sender ?? Email, clock ?? Clock, new StaticOptionsMonitor<ReminderOptions>(options ?? new ReminderOptions()),
            Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), log ?? new ReminderLog(), User, Rotation(clock), EmailTemplates,
            editions: Settings(), boundary: Boundary);

    /// <summary>The distribution options the service reads (RequireSharePoint), changed by a test as an administrator would.</summary>
    public DistributionOptions DistributionOptions { get; } = new();

    public DistributionService Distribution(IEmailSender? sender = null, ICurrentUser? user = null) => new(this, user ?? User, Store, sender ?? Email, Settings(), Metrics(),
        new BriefRenderer(new MarkdownService()), Clock, Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), Published,
        new StaticOptionsMonitor<DistributionOptions>(DistributionOptions), Live, new BriefService(this, user ?? User, Clock, Rotation(), Live));

    /// <summary>What the published list has parsed of each send, shared as the app's singleton is.</summary>
    public PublishedContentCache Published { get; } = new();

    public CorrectionService Corrections(IEmailSender? sender = null) => new(this, User, sender ?? Email, Settings(),
        new BriefRenderer(new MarkdownService()), Clock, Options.Create(new AppOptions { BaseUrl = "https://tide.example.org" }), Published);

    public void Dispose()
    {
        _connection?.Dispose();
        if (_sqlServer is null) return;
        using var db = PlainContext();
        db.Database.EnsureDeleted();
    }

    /// <summary>The smallest valid PNG (1x1).</summary>
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
}

/// <summary>
/// A strategy that retries, as SQL Server's does in production (EnableRetryOnFailure), so user-initiated transactions are
/// held to its rule, and an error production retries is retried here too: on SQL Server a serializable path's deadlock
/// victim (1205) is tried again, as there, rather than failing the test. Its delays are short, for a test's sake.
/// </summary>
internal sealed class RetryingStrategy(Microsoft.EntityFrameworkCore.Storage.ExecutionStrategyDependencies dependencies)
    : SqlServerRetryingExecutionStrategy(dependencies, 6, TimeSpan.FromMilliseconds(200), errorNumbersToAdd: null)
{
    // SQL Server's transient errors, as production's strategy has them; on SQLite, whose production strategy retries
    // nothing, none.
    protected override bool ShouldRetryOn(Exception exception) =>
        Dependencies.CurrentContext.Context.Database.IsSqlServer() && base.ShouldRetryOn(exception);
}

public static class ConfigBundleTestExtensions
{
    /// <summary>What an administrator does on the page: preview, read the warnings, import that preview.</summary>
    public static async Task<Tide.Application.Operations.BundlePreview> PreviewAndImportAsync(this Tide.Application.Operations.ConfigBundleService service,
        Tide.Application.Operations.ConfigBundle bundle, CancellationToken ct = default)
    {
        var preview = await service.PreviewAsync(bundle, ct);
        return await service.ImportAsync(bundle, preview.Fingerprint(), acknowledged: true, ct);
    }
}

/// <summary>A live meeting of <paramref name="brief"/>, as the services see it (<see cref="TestDb.Live"/>):
/// <paramref name="presenter"/> presenting it, and <paramref name="others"/> seated in it too (everyone, when none are
/// named).</summary>
public sealed class InMeeting(Guid brief, string presenter = "", params string[] others) : IMeetingsInProgress
{
    public bool IsLive(Guid briefId) => briefId == brief;

    public IReadOnlyList<SeatedMeeting> SeatedIn(string userId) =>
        userId == presenter || others.Length == 0 || others.Contains(userId) ? [new SeatedMeeting(default, brief, null, null, userId == presenter)] : [];
}
