using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services.SqlDialects;
using DataDeveloper.Models;
using DataDeveloper.Services;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramMenuEntryTests
{
    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.Oracle)]
    [InlineData(DatabaseType.PostgresSql)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.SqLite)]
    public void TablesFolder_OffersTheWholeSchema_OnEveryProvider(DatabaseType type)
    {
        var entry = DiagramMenuEntry.For(CreateNode(NodeType.Tables, "Tables", isFolder: true), SqlDialect.For(type));

        Assert.NotNull(entry);
        Assert.Equal("Show diagram", entry!.Header);
        Assert.Equal(TableDiagramScope.AllTables(), entry.Scope);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "dbo.city", "dbo", "city")]
    [InlineData(DatabaseType.Oracle, "HR.CITY", "HR", "CITY")]
    [InlineData(DatabaseType.PostgresSql, "public.city", "public", "city")]
    [InlineData(DatabaseType.MySql, "city", null, "city")]
    [InlineData(DatabaseType.SqLite, "city", null, "city")]
    public void Table_OffersItselfAndItsNeighbours_OnEveryProvider(DatabaseType type, string nodeName, string? schema, string name)
    {
        var entry = DiagramMenuEntry.For(CreateNode(NodeType.Table, nodeName), SqlDialect.For(type));

        Assert.NotNull(entry);
        Assert.Equal("Show diagram", entry!.Header);
        Assert.Equal(TableDiagramScope.RelatedTo(new DbObjectRef(DbObjectKind.Table, schema, name)), entry.Scope);
    }

    [Fact]
    public void Table_WithAnObjectRef_UsesIt()
    {
        var node = CreateNode(NodeType.Table, "main.city");
        var objectRef = new DbObjectRef(DbObjectKind.Table, "other", "town");
        typeof(SchemaNode).GetProperty(nameof(SchemaNode.ObjectRef))!.SetValue(node, objectRef);

        var entry = DiagramMenuEntry.For(node, SqlDialect.For(DatabaseType.SqLite));

        Assert.Equal(TableDiagramScope.RelatedTo(objectRef), entry!.Scope);
    }

    [Theory]
    [InlineData(NodeType.None)]
    [InlineData(NodeType.Connection)]
    [InlineData(NodeType.Connections)]
    [InlineData(NodeType.View)]
    [InlineData(NodeType.Views)]
    [InlineData(NodeType.Procedure)]
    [InlineData(NodeType.Procedures)]
    [InlineData(NodeType.Function)]
    [InlineData(NodeType.Functions)]
    [InlineData(NodeType.Column)]
    [InlineData(NodeType.Columns)]
    [InlineData(NodeType.Parameter)]
    [InlineData(NodeType.Parameters)]
    [InlineData(NodeType.Keys)]
    [InlineData(NodeType.PrimaryKey)]
    [InlineData(NodeType.UniqueKey)]
    [InlineData(NodeType.ForeignKey)]
    [InlineData(NodeType.Constraints)]
    [InlineData(NodeType.CheckConstraint)]
    [InlineData(NodeType.Indexes)]
    [InlineData(NodeType.Index)]
    [InlineData(NodeType.Triggers)]
    [InlineData(NodeType.Trigger)]
    [InlineData(NodeType.Sequences)]
    [InlineData(NodeType.Sequence)]
    [InlineData(NodeType.Synonyms)]
    [InlineData(NodeType.Synonym)]
    public void OtherNodes_HaveNoDiagramEntry(NodeType type)
    {
        Assert.Null(DiagramMenuEntry.For(CreateNode(type, "x"), SqlDialect.For(DatabaseType.SqLite)));
    }

    private static SchemaNode CreateNode(NodeType nodeType, string name, bool isFolder = false)
    {
        return (SchemaNode)Activator.CreateInstance(
            typeof(SchemaNode),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [nodeType, name, isFolder, null, false, null, null],
            culture: null)!;
    }
}
