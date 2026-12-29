using System.Reflection;
using Automaton.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class SideBySideMigrationTests
{
    private const string LastMigrationBeforeTheRule = "20261229122425_GatewayTunnelKey";

    [Test]
    public void EachNewMigrationFitsThePreviousVersionOrIsListedInStopFirst()
    {
        var listed = StopFirst(File.ReadAllLines(Path.Combine(TestContext.CurrentContext.TestDirectory, "stop-first.txt")));
        var found = typeof(DependencyInjection).Assembly.GetTypes()
            .Select(type => (Type: type, type.GetCustomAttribute<MigrationAttribute>()?.Id))
            .Where(item => item.Id is not null && string.CompareOrdinal(item.Id, LastMigrationBeforeTheRule) > 0 && !listed.Contains(item.Id))
            .SelectMany(item => Problems(((Migration)Activator.CreateInstance(item.Type)!).UpOperations).Select(problem => $"{item.Id}: {problem}"))
            .ToList();

        Assert.That(found, Is.Empty,
            "The previous version cannot run next to this change. Add the new column or table first and remove the old one in a later release, "
            + "or add the migration with a reason to docker/install/stop-first.txt.");
    }

    [Test]
    public void AddingIsAllowed()
    {
        Assert.That(Problems(Up(builder =>
        {
            builder.CreateTable("Notes", table => new { Id = table.Column<Guid>(), AppId = table.Column<Guid>() }, constraints: table =>
            {
                table.PrimaryKey("PK_Notes", note => note.Id);
                table.ForeignKey("FK_Notes_WebApps", note => note.AppId, "WebApps", "Id");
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
            ITableMigrationOperation table => $"{operation.GetType().Name} {table.Table}",
            _ => operation.GetType().Name
        }).ToList();

        bool Fits(MigrationOperation operation) => operation switch
        {
            CreateTableOperation => true,
            AddColumnOperation column => column.IsNullable || column.DefaultValue is not null || column.DefaultValueSql is not null || created.Contains(column.Table),
            CreateIndexOperation index => !index.IsUnique || created.Contains(index.Table),
            AddForeignKeyOperation key => created.Contains(key.Table),
            _ => false
        };
    }
}
