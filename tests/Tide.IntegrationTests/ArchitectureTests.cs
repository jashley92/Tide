using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Tide.Application.Abstractions;

namespace Tide.IntegrationTests;

/// <summary>
/// The layering rules, checked rather than remembered (docs/architecture/codebase-map.md): the domain depends on nothing
/// of ours, the application on the domain only, and pages never touch the database; they call a service, which checks
/// the user and the TLP ceiling.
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
    public void The_application_layer_uses_no_type_from_infrastructure_or_the_web_project()
    {
        // The reference check above, type by type: a signature can't reach above either.
        var offenders = App.GetTypes()
            .SelectMany(t => Signatures(t).Select(s => (Type: t, Used: s)))
            .Where(x => x.Used.Assembly == Infrastructure || x.Used.Assembly == Web)
            .Select(x => $"{x.Type.FullName} uses {x.Used.FullName}")
            .Distinct().ToList();
        offenders.Should().BeEmpty();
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

    private static IEnumerable<Type> Signatures(Type t)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        IEnumerable<Type> types = [];
        if (t.BaseType is { } b) types = types.Append(b);
        types = types.Concat(t.GetInterfaces())
            .Concat(t.GetFields(all).Select(f => f.FieldType))
            .Concat(t.GetProperties(all).Select(p => p.PropertyType))
            .Concat(t.GetMethods(all).SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)))
            .Concat(t.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => p.ParameterType)));
        return types.SelectMany(Unwrap);
    }

    private static IEnumerable<Type> Unwrap(Type t)
    {
        if (t.HasElementType) return Unwrap(t.GetElementType()!);
        if (!t.IsGenericType) return [t];
        return t.GetGenericArguments().SelectMany(Unwrap).Prepend(t.GetGenericTypeDefinition());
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
