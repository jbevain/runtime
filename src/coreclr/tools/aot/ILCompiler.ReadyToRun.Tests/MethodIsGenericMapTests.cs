// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ILCompiler.ReadyToRun.Tests.TestCasesRunner;
using ILCompiler.Reflection.ReadyToRun;
using Internal.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace ILCompiler.ReadyToRun.Tests;

/// <summary>
/// The MethodIsGenericMap has a bit per method, which the runtime reads by MethodDef row id.
/// </summary>
public class MethodIsGenericMapTests
{
    private readonly ITestOutputHelper _output;

    public MethodIsGenericMapTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // The test

    /// <summary>
    /// Uncompressed metadata (#-) can reach the MethodDef rows through a MethodPtr table, in another order than their
    /// row ids: the bits must still be in row id order. The generic method, rid 2, is listed first.
    /// </summary>
    [Fact]
    public void BitsAreInRowIdOrderWithAMethodPtrTable()
    {
        byte[] image = ModuleWithGenericMethodListedFirst();

        bool[] isGeneric = CompileAndReadMethodIsGenericMap(nameof(BitsAreInRowIdOrderWithAMethodPtrTable), image);

        Assert.Equal(MethodCount, isGeneric.Length);
        Assert.Equal([GenericMethodRowId], RowIdsOf(isGeneric));
    }

    // The module

    private const int MethodCount = 34; // the map is only emitted for more than 32 methods
    private const int GenericMethodRowId = 2;

    /// <summary>
    /// rid 1 is B.NotGeneric(), rid 2 A.Generic&lt;T&gt;(), rids 3 to 34 A.Filler0() to A.Filler31(); A's methods are
    /// listed first: MethodPtr is [2, 3, ..., 34, 1].
    /// </summary>
    private static byte[] ModuleWithGenericMethodListedFirst()
    {
        ushort[] methodPtr = [.. Enumerable.Range(2, MethodCount - 1).Select(rid => (ushort)rid), 1];
        ushort[] methodLists = [1, 1, MethodCount]; // <Module>, A, B

        return MethodPtrImage.Create((metadata, bodies) =>
        {
            var runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), new Version(4, 0, 0, 0), default,
                metadata.GetOrAddBlob(new byte[] { 0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a }), default, default);
            var @object = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));

            metadata.AddModule(0, metadata.GetOrAddString("MethodPtr.dll"), metadata.GetOrAddGuid(new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("MethodPtr"), new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.Sha1);

            var code = new InstructionEncoder(new BlobBuilder());
            code.OpCode(ILOpCode.Ret);
            int body = bodies.AddMethodBody(code);

            MethodDefinitionHandle Method(string name, int genericParameters = 0)
            {
                var signature = new BlobBuilder();
                new BlobEncoder(signature).MethodSignature(genericParameterCount: genericParameters).Parameters(0, r => r.Void(), _ => { });
                return metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, MethodImplAttributes.IL,
                    metadata.GetOrAddString(name), metadata.GetOrAddBlob(signature), body, default);
            }

            Method("NotGeneric");
            metadata.AddGenericParameter(Method("Generic", genericParameters: 1), GenericParameterAttributes.None, metadata.GetOrAddString("T"), 0);
            for (int i = 0; i < MethodCount - 2; i++)
                Method("Filler" + i);

            // Method lists are rewritten with the MethodPtr table.
            var attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed;
            metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            metadata.AddTypeDefinition(attributes, default, metadata.GetOrAddString("A"), @object, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            metadata.AddTypeDefinition(attributes, default, metadata.GetOrAddString("B"), @object, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(MethodCount));
        }, methodPtr, methodLists);
    }

    // Compiling with crossgen2 and reading the map

    /// <summary>
    /// Compiles an image with crossgen2, and decodes its MethodIsGenericMap: whether each method is generic, by row id.
    /// </summary>
    private bool[] CompileAndReadMethodIsGenericMap(string testName, byte[] image)
    {
        // Laid out like the test cases of R2RTestRunner.
        string directory = Path.Combine(AppContext.BaseDirectory, "R2RTestCases", testName, Guid.NewGuid().ToString("N")[..8]);
        _output.WriteLine($"Test '{testName}': baseOutputDir = {directory}");
        try
        {
            string input = Path.Combine(directory, "IL", "MethodPtr.dll");
            string output = Path.Combine(directory, "CG2", "MethodPtr.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(input)!);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllBytes(input, image);

            var result = new R2RDriver(_output).Compile(
            [
                input,
                "--targetos", TestPaths.TargetOS,
                "--targetarch", TestPaths.TargetArchitecture,
                "-r", Path.Combine(TestPaths.LibrariesDir, "*.dll"),
                "--out", output,
            ]);
            Assert.True(result.Success, $"crossgen2 failed:\n{result.StandardError}\n{result.StandardOutput}");

            var references = Directory.GetFiles(TestPaths.LibrariesDir, "*.dll").Append(input);
            return ReadMethodIsGenericMap(new ReadyToRunReader(new SimpleAssemblyResolver(references), output));
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("KEEP_R2R_TESTS") is null)
            {
                try { Directory.Delete(directory, true); }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// The method count, then one bit per method, most significant bit first.
    /// </summary>
    private static bool[] ReadMethodIsGenericMap(ReadyToRunReader reader)
    {
        Assert.True(reader.ReadyToRunHeader.Sections.TryGetValue(ReadyToRunSectionType.MethodIsGenericMap, out ReadyToRunSection section),
            "No MethodIsGenericMap section");

        int offset = reader.GetOffset(section.RelativeVirtualAddress);
        var isGeneric = new bool[reader.ImageReader.ReadInt32(ref offset)];
        byte chunk = 0;
        for (int i = 0; i < isGeneric.Length; i++)
        {
            if (i % 8 == 0)
                chunk = reader.ImageReader.ReadByte(ref offset);

            isGeneric[i] = ((chunk >> (7 - i % 8)) & 1) != 0;
        }

        return isGeneric;
    }

    private static int[] RowIdsOf(bool[] bits) => Enumerable.Range(1, bits.Length).Where(rid => bits[rid - 1]).ToArray();

    // Uncompressed metadata with a MethodPtr table

    /// <summary>
    /// Builds images with uncompressed metadata (#-) reaching the MethodDef rows through a MethodPtr table, which
    /// <see cref="MetadataBuilder"/> can't write: the image is built with compressed metadata (#~), then its tables stream
    /// is rewritten, in place.
    /// </summary>
    private static class MethodPtrImage
    {
        /// <summary>
        /// Builds a library with the metadata <paramref name="define"/> adds, the methods of the i-th TypeDef listed from
        /// position <paramref name="methodLists"/>[i] of <paramref name="methodPtr"/>, the MethodDef row ids in list order.
        /// Supports small heaps and tables, without fields.
        /// </summary>
        public static byte[] Create(Action<MetadataBuilder, MethodBodyStreamEncoder> define, ushort[] methodPtr, ushort[] methodLists)
        {
            var metadata = new MetadataBuilder();
            var il = new BlobBuilder();
            define(metadata, new MethodBodyStreamEncoder(il));

            // The rewritten tables stream gains a row count and the MethodPtr rows. The space comes from a blob added last,
            // at the end of the blob heap, the last stream: removed by the rewrite, so the size of the metadata doesn't change.
            int roomSize = sizeof(int) + sizeof(ushort) * methodPtr.Length;
            if (roomSize % 4 != 0 || roomSize >= 128)
                throw new NotSupportedException("The room must keep the heap aligned and have a one byte length prefix");

            BlobHandle room = metadata.GetOrAddBlob(new byte[roomSize - 1]);

            var image = new BlobBuilder();
            new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), il).Serialize(image);
            byte[] bytes = image.ToArray();
            Rewrite(bytes, MetadataTokens.GetHeapOffset(room), roomSize, methodPtr, methodLists);
            return bytes;
        }

        private const int ModuleRowSize = 10, TypeRefRowSize = 6, TypeDefRowSize = 14, TypeDefMethodListOffset = 12;
        private const int MethodPtrTable = 5;

        private static void Rewrite(byte[] image, int roomOffset, int roomSize, ushort[] methodPtr, ushort[] methodLists)
        {
            int metadataStart;
            using (var pe = new PEReader(ImmutableArray.Create(image)))
                metadataStart = pe.PEHeaders.MetadataStartOffset;

            Span<byte> root = image.AsSpan(metadataStart);
            var streams = ReadStreamHeaders(root);
            var tables = streams.Single(s => s.Name == "#~");
            var blob = streams.Single(s => s.Name == "#Blob");
            if (blob.Offset != streams.Max(s => s.Offset) || roomOffset + roomSize > blob.Size)
                throw new InvalidOperationException("The blob heap must be the last stream, with the room at its end");

            byte[] rewritten = RewriteTablesStream(root.Slice(tables.Offset, tables.Size).ToArray(), methodPtr, methodLists);
            if (rewritten.Length != tables.Size + roomSize)
                throw new InvalidOperationException("Unexpected size of the rewritten tables stream");

            // The tables grow, the blob heap loses the room, the streams in between shift.
            byte[] original = root.Slice(0, blob.Offset + blob.Size).ToArray();
            foreach (var stream in streams)
            {
                int shift = stream.Offset > tables.Offset ? roomSize : 0;
                int size = stream.Name == "#~" ? stream.Size + roomSize : stream.Name == "#Blob" ? stream.Size - roomSize : stream.Size;
                BinaryPrimitives.WriteInt32LittleEndian(root.Slice(stream.HeaderOffset), stream.Offset + shift);
                BinaryPrimitives.WriteInt32LittleEndian(root.Slice(stream.HeaderOffset + 4), size);
                if (stream.Name == "#~")
                    root[stream.HeaderOffset + 9] = (byte)'-';
            }

            rewritten.CopyTo(root.Slice(tables.Offset));
            foreach (var stream in streams.Where(s => s.Offset > tables.Offset))
            {
                if (stream.Name != "#Blob")
                {
                    original.AsSpan(stream.Offset, stream.Size).CopyTo(root.Slice(stream.Offset + roomSize));
                    continue;
                }

                // The blobs before the room, then the padding after it.
                original.AsSpan(stream.Offset, roomOffset).CopyTo(root.Slice(stream.Offset + roomSize));
                original.AsSpan(stream.Offset + roomOffset + roomSize, stream.Size - roomOffset - roomSize).CopyTo(root.Slice(stream.Offset + roomSize + roomOffset));
            }
        }

        private static List<(int HeaderOffset, int Offset, int Size, string Name)> ReadStreamHeaders(ReadOnlySpan<byte> root)
        {
            int position = 16 + BinaryPrimitives.ReadInt32LittleEndian(root.Slice(12));
            int count = BinaryPrimitives.ReadUInt16LittleEndian(root.Slice(position + 2));
            position += 4;

            var streams = new List<(int, int, int, string)>();
            for (int i = 0; i < count; i++)
            {
                int nameLength = root.Slice(position + 8).IndexOf((byte)0);
                streams.Add((position,
                    BinaryPrimitives.ReadInt32LittleEndian(root.Slice(position)),
                    BinaryPrimitives.ReadInt32LittleEndian(root.Slice(position + 4)),
                    System.Text.Encoding.ASCII.GetString(root.Slice(position + 8, nameLength))));
                position += 8 + ((nameLength + 4) & ~3);
            }

            return streams;
        }

        /// <summary>
        /// The tables stream with a MethodPtr table, and the method lists of the TypeDef rows set.
        /// </summary>
        private static byte[] RewriteTablesStream(byte[] stream, ushort[] methodPtr, ushort[] methodLists)
        {
            ulong valid = BinaryPrimitives.ReadUInt64LittleEndian(stream.AsSpan(8));
            if ((valid & 0x38) != 0 || (stream[6] & 0x7) != 0)
                throw new NotSupportedException("Only small heaps, without FieldPtr, Field nor MethodPtr tables");

            int RowCount(int table) => (valid & (1UL << table)) == 0 ? 0
                : BinaryPrimitives.ReadInt32LittleEndian(stream.AsSpan(24 + 4 * BitOperations.PopCount(valid & ((1UL << table) - 1))));

            // MethodPtr goes after the Module, TypeRef and TypeDef rows.
            int rowsStart = 24 + 4 * BitOperations.PopCount(valid);
            int typeDefs = RowCount(0) * ModuleRowSize + RowCount(1) * TypeRefRowSize;
            int beforeMethodPtr = typeDefs + RowCount(2) * TypeDefRowSize;
            if (methodLists.Length != RowCount(2))
                throw new ArgumentException("One method list per TypeDef row", nameof(methodLists));

            byte[] rows = stream.AsSpan(rowsStart, beforeMethodPtr).ToArray();
            for (int type = 0; type < methodLists.Length; type++)
                BinaryPrimitives.WriteUInt16LittleEndian(rows.AsSpan(typeDefs + type * TypeDefRowSize + TypeDefMethodListOffset), methodLists[type]);

            var rewritten = new List<byte>();
            rewritten.AddRange(stream.AsSpan(0, 8).ToArray());
            rewritten.AddRange(BitConverter.GetBytes(valid | (1UL << MethodPtrTable)));
            rewritten.AddRange(stream.AsSpan(16, 8).ToArray());
            for (int table = 0; table < 64; table++)
            {
                if (table == MethodPtrTable)
                    rewritten.AddRange(BitConverter.GetBytes(methodPtr.Length));
                else if ((valid & (1UL << table)) != 0)
                    rewritten.AddRange(BitConverter.GetBytes(RowCount(table)));
            }

            rewritten.AddRange(rows);
            foreach (ushort rid in methodPtr)
                rewritten.AddRange(BitConverter.GetBytes(rid));
            rewritten.AddRange(stream.AsSpan(rowsStart + beforeMethodPtr).ToArray());
            return rewritten.ToArray();
        }
    }
}
