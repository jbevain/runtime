// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

using Internal.Text;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Internal.TypeSystem.Ecma;

namespace ILCompiler.DependencyAnalysis.ReadyToRun
{
    public class MethodIsGenericMapNode : ModuleSpecificHeaderTableNode
    {
        private MetadataReader _metadata;

        public MethodIsGenericMapNode(EcmaModule module) : base(module)
        {
            _metadata = module.MetadataReader;
        }

        public static bool IsSupported(MetadataReader metadata)
        {
            // Only support this map with R2R images of some size
            return metadata.MethodDefinitions.Count > 32;
        }

        public override int ClassCode => 606284890;

        protected override string ModuleSpecificName => "__MethodIsGenericMap__";

        public override ObjectData GetData(NodeFactory factory, bool relocsOnly = false)
        {
            // This node does not trigger generation of other nodes.
            if (relocsOnly)
                return new ObjectData(Array.Empty<byte>(), Array.Empty<Relocation>(), 1, new ISymbolDefinitionNode[] { this });

            ObjectDataBuilder builder = new ObjectDataBuilder(factory, relocsOnly);
            builder.AddSymbol(this);

            int methodCount = _metadata.MethodDefinitions.Count;
            builder.EmitInt(methodCount);

            // One bit per method, most significant bit first, indexed by MethodDef row id as the runtime reads it.
            // MethodDefinitions isn't necessarily in row id order: with a MethodPtr table (uncompressed metadata),
            // it enumerates the methods in MethodPtr order.
            byte[] bits = new byte[(methodCount + 7) / 8];
            foreach (var methodDefinitionHandle in _metadata.MethodDefinitions)
            {
                var methodDefinition = _metadata.GetMethodDefinition(methodDefinitionHandle);
                if (methodDefinition.GetGenericParameters().Count > 0)
                {
                    int index = MetadataTokens.GetRowNumber(methodDefinitionHandle) - 1;
                    bits[index >> 3] |= (byte)(0x80 >> (index & 7));
                }
            }

            builder.EmitBytes(bits);

            return builder.ToObjectData();
        }
    }
}
