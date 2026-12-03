using System;
using DataDeveloper.Diagram;

namespace DataDeveloper.Interfaces;

/// <summary>
/// Keeps how the user left each diagram, per connection and diagram scope.
/// </summary>
public interface IDiagramViewStateStore
{
    DiagramViewState? Load(Guid connectionId, string scopeKey);
    void Save(Guid connectionId, string scopeKey, DiagramViewState state);
    void Delete(Guid connectionId, string scopeKey);
    void DeleteConnection(Guid connectionId);
}
