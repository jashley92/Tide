using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tide.Application.Abstractions;
using Tide.Application.Security;
using Tide.Domain.Entities;
using Tide.IntegrationTests.Audit;
using Tide.Web.Security;
using Tide.Web.Services;

namespace Tide.IntegrationTests;

/// <summary>The check of people's AD accounts (ADR 0034): only a clear answer does anything.</summary>
[Trait(Areas.Trait, Areas.Administration)]
public sealed class DirectoryCheckTests : IDisposable
{
    private static readonly Person Pat = new(BlockBench.Pat, BlockBench.PatSid);
    private readonly BlockBench _b = new();
    private readonly CapturingLogger _log = new();
    private readonly ILoggerFactory _loggers;
    private readonly DirectoryCheck _check;

    public DirectoryCheckTests()
    {
        _loggers = LoggerFactory.Create(l => l.AddProvider(_log));
        _check = new(_b.Ad, _b.Services.GetRequiredService<IServiceScopeFactory>(), new StaticOptionsMonitor<AccessOptions>(new AccessOptions()),
            _b.Clock, new Logger<DirectoryCheck>(_loggers));
    }

    public void Dispose()
    {
        _loggers.Dispose();
        _b.Dispose();
    }

    private Task Now(params Person[] people) => _check.RunAsync(people, everyone: true, default);

    private Task Later(params Person[] people)
    {
        _b.Clock.Now += TimeSpan.FromMinutes(2);
        return Now(people);
    }

    private CheckLevel Shown => SystemDiagnostics.DirectoryCheckItem(new AccessOptions(), _check.Status()).Level;

    [Theory]
    [InlineData(nameof(DirectoryState.Disabled))]
    [InlineData(nameof(DirectoryState.Expired))]
    public async Task ADisabledOrExpiredAccount_IsBlocked_AndLetBackInOnceEnabled(string state)
    {
        _b.Ad.Set(BlockBench.Pat, Enum.Parse<DirectoryState>(state));
        await Now(Pat);
        _b.Directory.On(BlockBench.SignIn())!.Origin.Should().Be(BlockOrigin.Directory);
        await Later(Pat);
        (await _b.Rows()).Should().ContainSingle("one block, however many checks");

        _b.Ad.Down = true;
        await Later();
        _b.Directory.On(BlockBench.SignIn()).Should().NotBeNull("no answer lets nobody back in");

        _b.Ad.Down = false;
        _b.Ad.Set(BlockBench.Pat, DirectoryState.Enabled);
        await Later();
        _b.Directory.On(BlockBench.SignIn()).Should().BeNull();
        _b.Db.SecurityEventSink.Of(SecurityEventKind.UserUnblocked).Should().ContainSingle().Which.What.Should().Contain("enabled again");
    }

    [Fact]
    public async Task AnAdministratorsBlock_IsNotLifted_ByAnEnabledAccount()
    {
        await _b.Service().BlockAsync(BlockBench.Pat, "why", confirmed: true);
        _b.Ad.Set(BlockBench.Pat, DirectoryState.Enabled);
        await Now(Pat);
        _b.Directory.On(BlockBench.SignIn()).Should().NotBeNull();
    }

    [Fact]
    public async Task NoAnswer_BlocksNobody_AndIsReportedOnce()
    {
        _b.Ad.Down = true;
        await Now(Pat);
        await Later(Pat);
        (await _b.Rows()).Should().BeEmpty();
        _check.Status().Unanswered.Should().Equal(BlockBench.Pat);
        _log.Messages.Should().ContainSingle(m => m.Contains("didn't say whether"));
        Shown.Should().Be(CheckLevel.Attention);
    }

    [Fact]
    public async Task AnAccountNotFound_IsBlocked_OnlyWhenASecondCheckAgrees()
    {
        await Now(Pat);
        await Now(Pat);
        (await _b.Rows()).Should().BeEmpty("two looks moments apart are one check");
        await Later(Pat);
        (await _b.Rows()).Should().ContainSingle();
    }

    [Fact]
    public async Task ManyDisabledAtOnce_IsHeldAsALikelyFault()
    {
        var people = Enumerable.Range(1, 10).Select(n => new Person($@"CORP\user{n}", $"S-1-5-21-1000-2000-3000-{2000 + n}")).ToArray();
        for (var i = 0; i < people.Length; i++) _b.Ad.Set(people[i].UserId, i < 2 ? DirectoryState.Disabled : DirectoryState.Enabled);
        await Now(people);
        (await _b.Rows()).Should().HaveCount(2, "two leavers are two leavers");
        Shown.Should().Be(CheckLevel.Ok);

        foreach (var p in people) _b.Ad.Set(p.UserId, DirectoryState.Disabled);
        await Later(people);
        (await _b.Rows()).Should().HaveCount(2, "the rest are held");
        _check.Status().Held.Should().HaveCount(8);
        _log.Messages.Should().ContainSingle(m => m.Contains("looks like a fault"));
        Shown.Should().Be(CheckLevel.Problem);
    }

    [Fact]
    public async Task PeopleHeld_AreNoLongerSaidToBe_OnceAnAdministratorBlocksThem()
    {
        var people = Enumerable.Range(1, 3).Select(n => new Person($@"CORP\user{n}", $"S-1-5-21-1000-2000-3000-{2000 + n}")).ToArray();
        foreach (var p in people) _b.Ad.Set(p.UserId, DirectoryState.Disabled);
        await Now(people);
        _check.Status().Held.Should().HaveCount(3);

        foreach (var p in people) await _b.Service().BlockAsync(p.UserId, "why", confirmed: true);
        await Later(people);
        Shown.Should().Be(CheckLevel.Ok);
    }

    [Fact]
    public async Task ASettingThatCantBeRead_DoesntRunTheCheckWithoutAPause()
    {
        var clock = new ManualClock();
        using var service = new DirectoryCheckHostedService(_check, new ActivePeople(), new OpenConnections(_b.Directory, clock, NullLogger<OpenConnections>.Instance),
            new BrokenOptions(), clock, new Logger<DirectoryCheckHostedService>(_loggers));
        await service.StartAsync(default);
        int Failures() => _log.Messages.Count(m => m.Contains("Checking people's AD accounts failed"));
        (await Poll.Until(() => clock.Pending > 0)).Should().BeTrue("it waits for the next check rather than ending");
        clock.Advance(TimeSpan.FromMinutes(2));
        (await Poll.Until(() => Failures() > 0)).Should().BeTrue();
        await Task.Delay(300);
        Failures().Should().Be(1);
        await service.StopAsync(default);
    }

    private sealed class BrokenOptions : Microsoft.Extensions.Options.IOptionsMonitor<AccessOptions>
    {
        public AccessOptions CurrentValue => throw new InvalidOperationException("Failed to convert configuration value 'two'");
        public AccessOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AccessOptions, string?> listener) => null;
    }

    [Fact]
    public async Task ADevSignIn_AndWindowsOwnAccounts_ArentAskedAbout()
    {
        await Now(new Person("dev:tester", null), new Person(@"NT AUTHORITY\SYSTEM", "S-1-5-18"));
        // Only Windows can read a SID apart; TIDE asks AD nowhere else.
        if (OperatingSystem.IsWindows()) _b.Ad.Asked.Should().BeEmpty();
        else _b.Ad.Asked.Should().NotContain("dev:tester");
    }

    [Fact]
    public async Task AnAnswer_IsNeverAnEarlierOne_AndAFailureOrATimeoutIsNoAnswer()
    {
        var state = DirectoryState.Enabled;
        var ad = new DirectoryAccounts(NullLogger.Instance,
            (account, sid) => state == DirectoryState.NoAnswer ? throw new InvalidOperationException("the DC is down") : new(state, account, sid));
        (await ad.LookAsync(BlockBench.Pat)).State.Should().Be(DirectoryState.Enabled);
        state = DirectoryState.Disabled;
        (await ad.LookAsync(BlockBench.Pat)).State.Should().Be(DirectoryState.Disabled);
        state = DirectoryState.NoAnswer;
        (await ad.LookAsync(BlockBench.Pat)).State.Should().Be(DirectoryState.NoAnswer);

        using var release = new ManualResetEventSlim();
        var slow = new DirectoryAccounts(NullLogger.Instance, (account, sid) =>
        {
            release.Wait(TimeSpan.FromSeconds(15));
            return new(DirectoryState.Disabled, account, sid);
        }, TimeSpan.FromMilliseconds(100));
        (await slow.LookAsync(BlockBench.Pat)).State.Should().Be(DirectoryState.NoAnswer);
        release.Set();
    }
}
