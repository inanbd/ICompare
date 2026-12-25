using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace ICompare.Core.Tests.Folders;

/// <summary>Makes small libraries that say which version they have. Windows finds it, and .NET does on other systems.</summary>
public static class FakeProgram
{
    private const ushort Neutral = 0x0409;
    private const ushort Unicode = 0x04B0;

    /// <param name="version">Four numbers.</param>
    /// <param name="product">The text for the version of the product, or null for the same version.</param>
    public static string Write(string path, string version, string? product = null, string description = "", string company = "")
    {
        product ??= version;
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(Path.GetFileNameWithoutExtension(path)), typeof(object).Assembly);
        Add<AssemblyFileVersionAttribute>(version);
        Add<AssemblyInformationalVersionAttribute>(product);
        Add<AssemblyTitleAttribute>(description);
        Add<AssemblyCompanyAttribute>(company);
        assembly.DefineDynamicModule("Library");
        var metadata = assembly.GenerateMetadata(out var code, out _);
        var header = new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll);
        var file = new BlobBuilder();
        new ManagedPEBuilder(header, new MetadataRootBuilder(metadata), code, nativeResources: new VersionResource(CreateVersion(version, product, description, company))).Serialize(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, file.ToArray());
        return path;

        void Add<TAttribute>(string value) =>
            assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(TAttribute).GetConstructor([typeof(string)])!, [value]));
    }

    /// <summary>The structure VS_VERSIONINFO.</summary>
    private static byte[] CreateVersion(string version, string product, string description, string company)
    {
        int[] numbers = [.. version.Split('.').Select(int.Parse)];
        uint high = (uint)((numbers[0] << 16) | numbers[1]), low = (uint)((numbers[2] << 16) | numbers[3]);
        uint[] numbersOfFile = [0xFEEF04BD, 0x10000, high, low, high, low, 0x3F, 0, 0x40004, 2, 0, 0, 0];
        return Block("VS_VERSION_INFO", [.. numbersOfFile.SelectMany(BitConverter.GetBytes)], false,
            Block("StringFileInfo", [], true, Block($"{Neutral:x4}{Unicode:x4}", [], true,
                Text("CompanyName", company), Text("FileDescription", description), Text("FileVersion", version), Text("ProductVersion", product))),
            Block("VarFileInfo", [], true, Block("Translation", [.. BitConverter.GetBytes(Neutral), .. BitConverter.GetBytes(Unicode)], false)));

        static byte[] Text(string name, string value) => Block(name, Encoding.Unicode.GetBytes(value + "\0"), true);

        static byte[] Block(string name, byte[] value, bool isText, params byte[][] children)
        {
            var bytes = new List<byte>([0, 0, .. BitConverter.GetBytes((ushort)(isText ? value.Length / 2 : value.Length)), .. BitConverter.GetBytes((ushort)(isText ? 1 : 0))]);
            bytes.AddRange(Encoding.Unicode.GetBytes(name + "\0"));
            Align();
            bytes.AddRange(value);
            foreach (byte[] child in children)
            {
                Align();
                bytes.AddRange(child);
            }

            (bytes[0], bytes[1]) = ((byte)bytes.Count, (byte)(bytes.Count >> 8));
            return [.. bytes];

            void Align()
            {
                while (bytes.Count % 4 != 0) bytes.Add(0);
            }
        }
    }

    /// <summary>A part with resources that contains only a version.</summary>
    private sealed class VersionResource(byte[] version) : ResourceSectionBuilder
    {
        private const int DirectorySize = 24;

        protected override void Serialize(BlobBuilder builder, SectionLocation location)
        {
            // Three levels: the kind of the resource, its number, and its language.
            WriteDirectory(16, 0x80000000u + DirectorySize);
            WriteDirectory(1, 0x80000000u + 2 * DirectorySize);
            WriteDirectory(Neutral, 3 * DirectorySize);
            builder.WriteInt32(location.RelativeVirtualAddress + 3 * DirectorySize + 16);
            builder.WriteInt32(version.Length);
            builder.WriteInt32(0);
            builder.WriteInt32(0);
            builder.WriteBytes(version);

            void WriteDirectory(int id, uint offset)
            {
                builder.WriteBytes(0, 12);
                builder.WriteUInt16(0);
                builder.WriteUInt16(1);
                builder.WriteInt32(id);
                builder.WriteUInt32(offset);
            }
        }
    }
}
