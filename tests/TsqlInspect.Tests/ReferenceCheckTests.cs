using System.CommandLine;
using TsqlInspect.Cli;
using TsqlInspect.Data;
using TsqlInspect.Diagnostics;
using TsqlInspect.Features.Dependencies;

namespace TsqlInspect.Tests;

public class ReferenceCheckTests
{
    private static readonly ResolvedObject Module = new()
    {
        ObjectId = 1,
        Name = "read.orders",
        Schema = "sales",
        TypeCode = "P",
        TypeDesc = "SQL_STORED_PROCEDURE",
    };

    [Theory]
    [InlineData("--schema dbo")]
    [InlineData("--type procedure")]
    [InlineData("--name-like %orders%")]
    [InlineData("--include-system")]
    public void NamedTargetsRejectListingFilters(string filter)
    {
        var root = CommandTree.Build();
        Assert.Single(root.Parse($"deps check dbo.P dbo.V {filter}").Errors);
        Assert.Empty(root.Parse($"deps check {filter}").Errors);
        Assert.Empty(root.Parse("deps check dbo.P dbo.V --no-rules").Errors);
        Assert.Equal(NextExecution.Compile, root.Parse("deps check").CommandResult.Command.GetDoc()!.Execution);
    }

    [Fact]
    public void ClassifiesLocalReferencesAndRetainsDistinctCaseAndClasses()
    {
        var local = new ReferenceName("OBJECT_OR_COLUMN", "dbo", "Orders");
        var unresolved = local with { Name = "orders" };
        var ambiguous = local with { Name = "Method" };
        var external = unresolved with { Database = "OtherDb" };
        var linked = unresolved with { Server = "Remote" };
        var type = unresolved with { Class = "TYPE" };
        var findings = new ReferenceCheck("Sales", Module).Analyze(
            [new(local, true, false, false), new(local, false, false, false),
             new(unresolved, false, false, false), new(unresolved, false, false, false),
             new(ambiguous, false, false, true), new(external, false, false, false),
             new(linked, false, false, false), new(type, false, false, false)], [], new Dictionary<ReferenceName, ReferenceCandidates>());
        Assert.Collection(findings,
            f => Assert.Equal("deps-unresolved-reference", f.Id),
            f => Assert.Equal("deps-ambiguous-reference", f.Id),
            f => Assert.Equal("TYPE", f.Facts["referencedClass"]!.GetValue<string>()));
        Assert.Equal("orders", findings[0].Facts["referencedEntity"]!.GetValue<string>());
        Assert.Equal(CausalStatuses.Corroborated, findings[0].CausalStatus);
        Assert.Equal(CausalStatuses.Unverified, findings[1].CausalStatus);
        Assert.Collection(findings[0].NextActionList(),
            action => Assert.Equal(["ddl", "get", Module.Quoted, "-d", "Sales"], action.Argv),
            action => Assert.Equal(["deps", "get", Module.Quoted, "--direction", "referenced", "-d", "Sales"], action.Argv));
    }

    [Theory]
    [InlineData(true, false, false, "deps-unresolved-reference")]
    [InlineData(false, false, false, "deps-caller-dependent")]
    [InlineData(true, true, false, null)]
    [InlineData(true, false, true, "deps-caller-dependent")]
    public void CallerDependentReferencesUseVisibleCatalogEvidence(bool visible, bool system, bool hasCandidate, string? rule)
    {
        var name = new ReferenceName("OBJECT_OR_COLUMN", null, "proc");
        var candidates = new Dictionary<ReferenceName, ReferenceCandidates>
        {
            [name] = new(system, hasCandidate ? ["dbo"] : [], visible),
        };
        var row = new ReferencedEntity(name, false, true, false);
        Assert.True(ReferenceCheck.NeedsCandidates(row));
        Assert.False(ReferenceCheck.NeedsCandidates(row with { Name = name with { Database = "OtherDb" } }));
        var findings = new ReferenceCheck("Sales", Module).Analyze([row], [], candidates);
        if (rule is null)
        {
            Assert.Empty(findings);
            return;
        }
        var finding = Assert.Single(findings);
        Assert.Equal(rule, finding.Id);
        Assert.Equal(hasCandidate ? "dbo" : null, finding.Facts["candidateSchemas"]?[0]?.GetValue<string>());
    }

    [Theory]
    [InlineData(207, "Invalid column name 'old'.", CausalStatuses.Confirmed, false)]
    [InlineData(208, "Invalid object name '#session'.", CausalStatuses.Unverified, true)]
    [InlineData(2020, "Column dependencies are incomplete.", CausalStatuses.Unverified, false)]
    [InlineData(8158, "The view has more columns than were specified.", CausalStatuses.Confirmed, false)]
    [InlineData(8159, "The view has fewer columns than were specified.", CausalStatuses.Confirmed, false)]
    public void BindingErrorsPreserveReferenceRowsAndReportCause(int number, string message, string status, bool maybeTempTable)
    {
        var name = new ReferenceName("OBJECT_OR_COLUMN", "dbo", "Missing");
        Assert.True(ReferenceCheck.IsBindingError(number));
        var errors = new ReferenceError[] { new(number, message), new(2020, "Incomplete.") };
        var findings = new ReferenceCheck("Sales", Module).Analyze([new(name, false, false, false)], errors,
            new Dictionary<ReferenceName, ReferenceCandidates>());
        Assert.Equal(2, findings.Count);
        Assert.Equal("deps-broken-reference", findings[0].Id);
        Assert.Equal(status, findings[0].CausalStatus);
        Assert.Equal(maybeTempTable, findings[0].Facts["maybeTempTable"]?.GetValue<bool>() ?? false);
        Assert.Equal(number, findings[0].Facts["sqlErrorNumbers"]![0]!.GetValue<int>());
        Assert.Equal("deps-unresolved-reference", findings[1].Id);
    }

    [Theory]
    [InlineData(-2, CoverageStatus.Timeout)]
    [InlineData(229, CoverageStatus.PermissionDenied)]
    [InlineData(297, CoverageStatus.PermissionDenied)]
    [InlineData(300, CoverageStatus.PermissionDenied)]
    [InlineData(2020, null)]
    public void SkipReasonsReadAllErrors(int number, string? status)
    {
        var skip = ReferenceCheck.SkipReason([new(2020, "Incomplete"), new(number, "Detail")]);
        Assert.Equal(status, skip?.Status);
        Assert.Equal(status is null ? null : "Detail", skip?.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SummaryAndCoverageSurviveFindingLimits(bool noRules)
    {
        var result = new ReferenceCheckResult("Sales");
        result.Skip("[dbo].[Encrypted]", "PROCEDURE", "encrypted", "Encrypted.");
        result.AddCheck(Module, new([new(new("OBJECT_OR_COLUMN", "dbo", "Missing"), false, false, false)],
            [new(2020, "Incomplete.")]), new Dictionary<ReferenceName, ReferenceCandidates>());
        var (context, option) = OutputContext(noRules);
        var response = Handler.Success(context, result.ToJson(context, option));
        var data = response["data"]!;
        Assert.Equal(2, data["summary"]!["modulesTargeted"]!.GetValue<int>());
        Assert.Equal(1, data["summary"]!["modulesChecked"]!.GetValue<int>());
        Assert.Equal(1, data["summary"]!["modulesSkipped"]!.GetValue<int>());
        Assert.Equal(1, data["summary"]!["modulesWithFindings"]!.GetValue<int>());
        Assert.Equal(2, data["summary"]!["total"]!.GetValue<int>());
        Assert.Equal("deps-broken-reference", Assert.Single(data["findings"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.Equal("partial", response["meta"]!["completeness"]!.GetValue<string>());
        Assert.Equal(1, response["meta"]!["returnedCount"]!.GetValue<long>());
        Assert.Equal(2, response["meta"]!["totalCount"]!.GetValue<long>());
        Assert.True(response["meta"]!["truncated"]!.GetValue<bool>());
        Assert.Equal(1, data["coverage"]!["referencedEntities"]!["byReason"]!["encrypted"]!.GetValue<int>());
        Assert.Equal(1, data["coverage"]!["referencedEntities"]!["byReason"]!["incompleteBinding"]!.GetValue<int>());
        if (noRules) Assert.Null(data["rules"]);
        else Assert.Equal("deps-broken-reference", Assert.Single(data["rules"]!.AsObject()).Key);
    }

    [Fact]
    public void ReportsCollectedEmptyResultsAndPermissionLimitedCatalogs()
    {
        var (context, option) = OutputContext(false);
        var result = new ReferenceCheckResult("Sales");
        var coverage = result.ToJson(context, option)["coverage"]!["referencedEntities"]!;
        Assert.Equal("collected", coverage["status"]!.GetValue<string>());
        Assert.Equal(0, coverage["rowCount"]!.GetValue<int>());
        Assert.NotNull(coverage["absenceMeaning"]);
        result.CatalogVisibilityLimited = true;
        coverage = result.ToJson(context, option)["coverage"]!["referencedEntities"]!;
        Assert.Equal(CoverageStatus.Omitted, coverage["status"]!.GetValue<string>());
        Assert.Null(coverage["absenceMeaning"]);
    }

    private static (CommandContext Context, Option<bool> NoRules) OutputContext(bool noRules)
    {
        var parsed = CommandTree.Build().Parse(noRules ? "deps check --max-rows 1 --no-rules" : "deps check --max-rows 1");
        var option = parsed.CommandResult.Command.Options.OfType<Option<bool>>().Single(o => o.Name == "--no-rules");
        return (new CommandContext(parsed, "deps check"), option);
    }
}
