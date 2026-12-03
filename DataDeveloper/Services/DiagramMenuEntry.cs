using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Models;

namespace DataDeveloper.Services;

/// <summary>
/// The "Show diagram" entry the Schema Explorer offers for a node, and the diagram it opens.
/// </summary>
public sealed record DiagramMenuEntry(string Header, TableDiagramScope Scope)
{
    public const string ShowDiagramHeader = "Show diagram";

    /// <summary>
    /// A table shows itself and the tables related to it; the Tables folder shows the whole schema.
    /// Other nodes have no diagram entry.
    /// </summary>
    public static DiagramMenuEntry? For(SchemaNode node, ISqlDialect dialect)
    {
        switch (node.NodeType)
        {
            case NodeType.Tables:
                return new DiagramMenuEntry(ShowDiagramHeader, TableDiagramScope.AllTables());
            case NodeType.Table:
                var table = DbObjectRef.FromSchemaNode(node, dialect);
                return table is null ? null : new DiagramMenuEntry(ShowDiagramHeader, TableDiagramScope.RelatedTo(table));
            default:
                return null;
        }
    }
}
