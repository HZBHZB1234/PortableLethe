// VersionTable.cs - IL2CPP metadata 版本表（移植自 universal/versions.py）。
// rec = 固定记录大小；null 表示无固定记录大小（字节流/变长表）；0 表示零尺寸节。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    public sealed class VersionInfo
    {
        public string[] Names;
        public Dictionary<string, int?> Rec;
    }

    public static class VersionTable
    {
        public static readonly string[] V39Names =
        {
            "stringLiteral", "stringLiteralData", "string", "events", "properties",
            "methods", "parameterDefaultValues", "fieldDefaultValues",
            "fieldAndParameterDefaultValueData", "fieldMarshaledSizes", "parameters",
            "fields", "genericParameters", "genericParameterConstraints",
            "genericContainers", "nestedTypes", "interfaces", "vtableMethods",
            "interfaceOffsets", "typeDefinitions", "images", "assemblies", "fieldRefs",
            "referencedAssemblies", "attributeData", "attributeDataRange",
            "unresolvedVirtualCallParameterTypes",
            "unresolvedVirtualCallParameterRanges", "windowsRuntimeTypeNames",
            "windowsRuntimeStrings", "exportedTypeDefinitions"
        };

        public static readonly Dictionary<string, int?> V39Rec = new Dictionary<string, int?>
        {
            { "stringLiteral", 4 },
            { "stringLiteralData", null },      // 字节流（size≈count）
            { "string", null },                 // 变长表
            { "events", 24 },
            { "properties", 20 },
            { "methods", 32 },
            { "parameterDefaultValues", 12 },
            { "fieldDefaultValues", 12 },
            { "fieldAndParameterDefaultValueData", 1 },
            { "fieldMarshaledSizes", 12 },
            { "parameters", 12 },
            { "fields", 12 },
            { "genericParameters", 14 },
            { "genericParameterConstraints", 4 },
            { "genericContainers", 16 },
            { "nestedTypes", 4 },
            { "interfaces", 4 },
            { "vtableMethods", 4 },
            { "interfaceOffsets", 8 },
            { "typeDefinitions", 82 },
            { "images", 36 },
            { "assemblies", 68 },
            { "fieldRefs", 8 },
            { "referencedAssemblies", 4 },
            { "attributeData", null },          // 字节流（size≈count）
            { "attributeDataRange", 8 },
            { "unresolvedVirtualCallParameterTypes", 4 },
            { "unresolvedVirtualCallParameterRanges", 8 },
            { "windowsRuntimeTypeNames", 0 },
            { "windowsRuntimeStrings", 0 },
            { "exportedTypeDefinitions", 4 }
        };

        public static VersionInfo Get(int metadataVersion)
        {
            if (metadataVersion != 39)
                throw new ArgumentException(
                    string.Format("unsupported IL2CPP metadata version {0}", metadataVersion));
            var v = new VersionInfo();
            v.Names = V39Names;
            v.Rec = V39Rec;
            return v;
        }
    }
}
