using Autodesk.Revit.DB;

namespace RevitMCPCommandSet.Utils
{
    // Compiled into both assemblies so socket services and commands use the same width.
    internal static class ElementIdValue
    {
        public static long Read(ElementId id)
        {
#if REVIT2024_OR_GREATER
            // ElementId.Value (Int64) replaced IntegerValue in Revit 2024.
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }
    }
}
