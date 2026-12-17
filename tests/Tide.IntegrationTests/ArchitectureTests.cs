using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;

namespace Tide.IntegrationTests;

/// <summary>
/// The layering rules, checked rather than remembered (docs/architecture/codebase-map.md): the domain depends on nothing
/// of ours, the application on the domain only, and pages never touch the database; they call a service, which checks
/// the user and the TLP ceiling; and only the suggestion pipeline calls the AI provider.
/// </summary>
public class ArchitectureTests
{
    private static readonly Assembly Domain = typeof(Domain.Entities.Article).Assembly;
    private static readonly Assembly App = typeof(IAppDbContext).Assembly;
    private static readonly Assembly Infrastructure = typeof(Infrastructure.Persistence.AppDbContext).Assembly;
    private static readonly Assembly Web = typeof(Web.Components.App).Assembly;

    [Theory]
    [InlineData("Tide.Domain", new[] { "Tide.Application", "Tide.Infrastructure", "Tide.Web", "Tide.Migrations.SqlServer" })]
    [InlineData("Tide.Application", new[] { "Tide.Infrastructure", "Tide.Web", "Tide.Migrations.SqlServer" })]
    [InlineData("Tide.Infrastructure", new[] { "Tide.Web" })]
    public void A_layer_references_none_of_the_layers_above_it(string layer, string[] above)
    {
        var assembly = new[] { Domain, App, Infrastructure, Web }.Single(a => a.GetName().Name == layer);
        assembly.GetReferencedAssemblies().Select(r => r.Name).Should().NotIntersectWith(above, $"{layer} sits below them");
    }

    [Fact]
    public void No_component_injects_the_database()
    {
        var offenders = Web.GetTypes()
            .Where(t => typeof(ComponentBase).IsAssignableFrom(t))
            .SelectMany(t => Injected(t).Where(IsDatabase).Select(d => $"{t.FullName} injects {d.Name}"))
            .ToList();
        offenders.Should().BeEmpty("a page calls a service, which checks the user and the TLP ceiling; it never queries itself");
    }

    [Fact]
    public void The_component_check_would_catch_an_injected_context()
    {
        Injected(typeof(PlantedPage)).Where(IsDatabase).Should().HaveCount(2);
        Injected(typeof(PlantedConstructorPage)).Where(IsDatabase).Should().ContainSingle();
    }

    // The files that may name the AI provider: its interface, the pipeline (the one route to it), the implementations and
    // their registration. Anything else goes through SuggestionPipeline, which holds every AI use to the TLP guard and records it.
    private static readonly string[] MayNameTheProvider =
    [
        "src/Tide.Application/Assist/IThreatIntelAssistant.cs",
        "src/Tide.Application/Assist/SuggestionPipeline.cs",
        "src/Tide.Infrastructure/Assist/AzureOpenAiAssistant.cs",
        "src/Tide.Infrastructure/Assist/LocalModelAssistant.cs",
        "src/Tide.Infrastructure/DependencyInjection.cs",
    ];

    [Fact]
    public void Only_the_suggestion_pipeline_calls_the_AI_provider()
    {
        var root = RehearsalReadOnlyTests.Root();
        var sep = Path.DirectorySeparatorChar;
        var offenders = new[] { "*.cs", "*.razor" }
            .SelectMany(e => Directory.EnumerateFiles(Path.Combine(root, "src"), e, SearchOption.AllDirectories))
            .Where(p => !p.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !p.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .Select(p => Path.GetRelativePath(root, p).Replace(sep, '/'))
            .Where(p => !MayNameTheProvider.Contains(p) && NamesTheProvider(File.ReadAllText(Path.Combine(root, p))))
            .ToList();
        offenders.Should().BeEmpty("an AI feature builds a SuggestionSpec and goes through SuggestionPipeline, never the provider itself (ADR 0004)");
        MayNameTheProvider.Should().OnlyContain(p => File.Exists(Path.Combine(root, p)), "each allowed file is still there");
    }

    [Theory]
    [InlineData("public sealed class Planted(IThreatIntelAssistant ai)", true)]
    [InlineData("var ai = services.GetRequiredService<Tide.Application.Assist.IThreatIntelAssistant>();", true)]
    [InlineData("services.AddSingleton<AzureOpenAiAssistant>(); public sealed class Planted(AzureOpenAiAssistant ai)", true)]
    [InlineData("public sealed class Planted(SuggestionPipeline pipeline)", false)]
    public void The_provider_scan_would_catch_a_direct_call(string source, bool caught) => NamesTheProvider(source).Should().Be(caught);

    // The interface and every type implementing it, so a concrete provider (epic 17's local one too) can't be injected
    // around the pipeline either.
    private static readonly string[] ProviderNames =
    [
        nameof(Application.Assist.IThreatIntelAssistant),
        .. new[] { App, Infrastructure, Web }
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(Application.Assist.IThreatIntelAssistant).IsAssignableFrom(t))
            .Select(t => t.Name),
    ];

    private static bool NamesTheProvider(string source) => ProviderNames.Any(n => source.Contains(n, StringComparison.Ordinal));

    private static bool IsDatabase(Type t) =>
        t == typeof(IAppDbContext) || t == typeof(IAppDbContextFactory) || typeof(DbContext).IsAssignableFrom(t)
        || t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IDbContextFactory<>);

    // [Inject] properties (inherited ones too) and constructor parameters.
    private static IEnumerable<Type> Injected(Type component)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (var t = component; t is not null && t != typeof(ComponentBase); t = t.BaseType)
            foreach (var p in t.GetProperties(all | BindingFlags.DeclaredOnly))
                if (p.GetCustomAttribute<InjectAttribute>() is not null) yield return p.PropertyType;
        foreach (var c in component.GetConstructors(all))
            foreach (var p in c.GetParameters()) yield return p.ParameterType;
    }

    private sealed class PlantedPage : ComponentBase
    {
        [Inject] private IAppDbContextFactory Dbs { get; set; } = null!;
        [Inject] private IDbContextFactory<Infrastructure.Persistence.AppDbContext> Raw { get; set; } = null!;
    }

    private sealed class PlantedConstructorPage(IAppDbContextFactory dbs) : ComponentBase
    {
        public IAppDbContextFactory Dbs => dbs;
    }
}
