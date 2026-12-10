using System.Reflection;
using System.Text.RegularExpressions;

namespace Tide.TestSupport;

/// <summary>
/// The product areas a test can be tagged with, as <c>[Trait("Area", Areas.Distribution)]</c> on its class or on the test
/// itself (a test can carry more than one). <c>dotnet test --filter Area=Distribution</c> then runs the area's feature
/// files and every review-round test that pins a defect in it. The list in docs/development/testing.md ("Which tests
/// cover what") says what each holds.
/// </summary>
public static partial class Areas
{
    public const string Trait = "Area";

    public const string Actions = "Actions";
    public const string Administration = "Administration";
    public const string Adversaries = "Adversaries";
    public const string Api = "Api";
    public const string Articles = "Articles";
    public const string Briefs = "Briefs";
    public const string Distribution = "Distribution";
    public const string Intake = "Intake";
    public const string Library = "Library";
    public const string Metrics = "Metrics";
    public const string Platform = "Platform";
    public const string Present = "Present";
    public const string Rotation = "Rotation";
    public const string Search = "Search";
    public const string Stack = "Stack";

    public static readonly IReadOnlySet<string> All = typeof(Areas).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral && f.Name != nameof(Trait)).Select(f => (string)f.GetRawConstantValue()!).ToHashSet(StringComparer.Ordinal);

    /// <summary>A class named after a review round rather than a feature (ActionsRound1BugTests, BugPass7Tests).</summary>
    [GeneratedRegex(@"Round\d|BugPass|Bug(Round|Tests)")]
    private static partial Regex RoundNamed();

    /// <summary>The areas a test carries: its own and its class's.</summary>
    public static IEnumerable<string> Of(MethodInfo test) =>
        new MemberInfo[] { test, test.DeclaringType! }.SelectMany(m => m.GetCustomAttributesData())
            .Where(a => a.AttributeType == typeof(TraitAttribute) && (string?)a.ConstructorArguments[0].Value == Trait)
            .Select(a => (string)a.ConstructorArguments[1].Value!);

    /// <summary>Every test in the assembly.</summary>
    public static IEnumerable<MethodInfo> Tests(Assembly assembly) =>
        assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<FactAttribute>().Any());

    /// <summary>The round-named tests in the assembly that carry no area, as Class.Method.</summary>
    public static IEnumerable<string> UntaggedRoundTests(Assembly assembly) =>
        Tests(assembly).Where(t => RoundNamed().IsMatch(t.DeclaringType!.Name) && !Of(t).Any()).Select(Name);

    /// <summary>Every area in the assembly that isn't one of the constants above, as "Class.Method: area".</summary>
    public static IEnumerable<string> UnknownAreas(Assembly assembly) =>
        Tests(assembly).SelectMany(t => Of(t).Where(a => !All.Contains(a)).Select(a => $"{Name(t)}: {a}"));

    private static string Name(MethodInfo test) => test.DeclaringType!.Name + "." + test.Name;
}
