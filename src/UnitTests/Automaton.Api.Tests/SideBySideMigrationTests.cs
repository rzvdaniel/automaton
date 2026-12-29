using System.Reflection;
using Automaton.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class SideBySideMigrationTests
{
    private static readonly string[] BeforeTheRule =
    [
        "20261103150412_PostgreSqlBaseline",
        "20261108194225_AppTeamSharing",
        "20261111135757_DropFlowAndCustomStepTables",
        "20261116101134_AppCustomDomainLiveAt",
        "20261116171018_DropAiGuidanceDocuments",
        "20261118092043_AppHomeCardInvalidReason",
        "20261122234647_RemoveSubscriptionPlans",
        "20261130124310_DropAiChatHistory",
        "20261225101549_CompanyLinkProviderUserIdExact"
    ];

    [Test]
    public void EachMigrationFitsThePreviousVersionOrIsListedInStopFirst()
    {
        var listed = StopFirst(File.ReadAllLines(Path.Combine(TestContext.CurrentContext.TestDirectory, "stop-first.txt")));

        Assert.That(Unlisted([.. listed, .. BeforeTheRule]), Is.Empty,
            "The previous version cannot run next to this change. Add the new column or table first and remove the old one in a later release, "
            + "or add the migration with a reason to docker/install/stop-first.txt.");
    }

    [Test]
    public void TheMigrationsBeforeTheRuleAreFoundUntilTheyAreListed()
    {
        Assert.That(Unlisted([]), Is.EquivalentTo(BeforeTheRule));
        Assert.That(Unlisted(StopFirst([$"{BeforeTheRule[0]}: tested here"])), Is.EquivalentTo(BeforeTheRule[1..]));
    }

    private static List<string> Unlisted(IReadOnlyCollection<string> listed) => typeof(DependencyInjection).Assembly.GetTypes()
        .Select(type => (Type: type, Id: type.GetCustomAttribute<MigrationAttribute>()?.Id ?? ""))
        .Where(item => item.Id.Length > 0 && !listed.Contains(item.Id))
        .Where(item => Problems(((Migration)Activator.CreateInstance(item.Type)!).UpOperations).Count > 0)
        .Select(item => item.Id)
        .Order(StringComparer.Ordinal)
        .ToList();

    [Test]
    public void AddingIsAllowed()
    {
        Assert.That(Problems(Up(builder =>
        {
            builder.CreateTable("Notes", table => new { Id = table.Column<Guid>(), AppId = table.Column<Guid>() }, constraints: table =>
            {
                table.PrimaryKey("PK_Notes", note => note.Id);
                table.ForeignKey("FK_Notes_WebApps", note => note.AppId, "WebApps", "Id", onDelete: ReferentialAction.Cascade);
            });
            builder.CreateIndex("IX_Notes_AppId", "Notes", "AppId", unique: true);
            builder.AddColumn<string>("Title", "WebApps", nullable: true);
            builder.AddColumn<bool>("IsNew", "WebApps", nullable: false, defaultValue: false);
            builder.AddColumn<DateTime>("SeenAt", "WebApps", nullable: false, defaultValueSql: "now()");
            builder.CreateIndex("IX_WebApps_Title", "WebApps", "Title");
        })), Is.Empty);
    }

    private static IEnumerable<TestCaseData> Refused()
    {
        yield return Case("required column", builder => builder.AddColumn<string>("Title", "WebApps", nullable: false));
        yield return Case("unique index", builder => builder.CreateIndex("IX", "WebApps", "Title", unique: true));
        yield return Case("foreign key", builder => builder.AddForeignKey("FK", "WebApps", "AppId", "Projects", principalColumn: "Id"));
        yield return Case("table that keeps the old version from deleting", builder => builder.CreateTable("Notes",
            table => new { AppId = table.Column<Guid>() },
            constraints: table => table.ForeignKey("FK", note => note.AppId, "WebApps", "Id", onDelete: ReferentialAction.Restrict)));
        yield return Case("changed column", builder => builder.AlterColumn<string>("Title", "WebApps", type: "text"));
        yield return Case("dropped column", builder => builder.DropColumn("Title", "WebApps"));
        yield return Case("dropped table", builder => builder.DropTable("WebApps"));
        yield return Case("renamed column", builder => builder.RenameColumn("Title", "WebApps", "Name"));
        yield return Case("renamed table", builder => builder.RenameTable("WebApps", newName: "Apps"));
        yield return Case("sql", builder => builder.Sql("UPDATE \"WebApps\" SET \"Title\" = ''"));
        yield return Case("data", builder => builder.DeleteData("WebApps", "Id", 1));

        static TestCaseData Case(string name, Action<MigrationBuilder> up) => new TestCaseData(up).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(Refused))]
    public void AnythingElseIsRefused(Action<MigrationBuilder> up) => Assert.That(Problems(Up(up)), Has.Count.EqualTo(1));

    [Test]
    public void AListedChangeNeedsAReason()
    {
        Assert.That(StopFirst(["# note", "", "20270101000000_DropOld: nothing reads it since 0.2.290"]), Is.EqualTo(new[] { "20270101000000_DropOld" }));
        Assert.That(() => StopFirst(["20270101000000_DropOld:  "]), Throws.TypeOf<FormatException>());
        Assert.That(() => StopFirst(["20270101000000_DropOld"]), Throws.TypeOf<FormatException>());
    }

    private static IReadOnlyList<MigrationOperation> Up(Action<MigrationBuilder> up)
    {
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        up(builder);
        return builder.Operations;
    }

    private static HashSet<string> StopFirst(IEnumerable<string> lines) => lines
        .Where(line => line.Length > 0 && !line.StartsWith('#'))
        .Select(line => line.Split(':', 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 } change, { Length: > 0 }]
            ? change : throw new FormatException($"Write '<migration id or issue>: <reason>', not '{line}'."))
        .ToHashSet(StringComparer.Ordinal);

    private static List<string> Problems(IReadOnlyList<MigrationOperation> operations)
    {
        var created = operations.OfType<CreateTableOperation>().Select(table => table.Name).ToHashSet(StringComparer.Ordinal);
        return operations.Where(operation => !Fits(operation)).Select(operation => operation switch
        {
            ColumnOperation column => $"{operation.GetType().Name} {column.Table}.{column.Name}",
            CreateTableOperation table => $"{operation.GetType().Name} {table.Name}",
            ITableMigrationOperation table => $"{operation.GetType().Name} {table.Table}",
            _ => operation.GetType().Name
        }).ToList();

        bool Fits(MigrationOperation operation) => operation switch
        {
            CreateTableOperation table => table.ForeignKeys.All(key => created.Contains(key.PrincipalTable)
                || key.OnDelete is ReferentialAction.Cascade or ReferentialAction.SetNull),
            AddColumnOperation column => column.IsNullable || column.DefaultValue is not null || column.DefaultValueSql is not null || created.Contains(column.Table),
            CreateIndexOperation index => !index.IsUnique || created.Contains(index.Table),
            AddForeignKeyOperation key => created.Contains(key.Table),
            _ => false
        };
    }
}
