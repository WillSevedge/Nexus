using Nexus.Agent;
using Autodesk.Revit.DB;

namespace Nexus.Agent.Revit.Readers;

internal static class RevitReaders
{
    public static ReaderRegistry<Document> CreateRegistry()
    {
        var registry = new ReaderRegistry<Document>();
        registry.Register(new SheetsReader());
        registry.Register(new ProjectInfoReader());
        registry.Register(new RevisionsReader());
        registry.Register(new FabricationPartsReader());
        registry.Register(new FabricationDatabaseReader());

        return registry;
    }
}
