using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace soft.square.net.ElsaStudio.Host.Tests;

/// <summary>
/// The texts Elsa Studio's own code asks its localizer for, read from the compiled packages: every literal passed to
/// <c>ILocalizer</c>'s indexer. Texts built at run time (activity names from the server, for example) are not literals
/// and are not found here.
/// </summary>
internal static class StudioTexts
{
    private static readonly OpCode[] Short = new OpCode[256];
    private static readonly OpCode[] Long = new OpCode[256];

    static StudioTexts()
    {
        foreach (var field in typeof(OpCodes).GetFields())
        {
            var code = (OpCode)field.GetValue(null)!;
            var value = (ushort)code.Value;
            if (value < 256) Short[value] = code;
            else Long[value & 255] = code;
        }
    }

    public static SortedSet<string> Read()
    {
        var texts = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "Elsa.Studio*.dll"))
            Read(file, texts);
        return texts;
    }

    private static void Read(string file, SortedSet<string> texts)
    {
        using var image = new PEReader(File.OpenRead(file));
        var metadata = image.GetMetadataReader();
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0) continue;
            var code = image.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
            string? literal = null; // the text loaded by the instruction just before
            for (var at = 0; at < code.Length;)
            {
                var operation = code[at] == 0xFE ? Long[code[++at]] : Short[code[at]];
                at++;
                if (operation.OperandType == OperandType.InlineMethod && literal is not null &&
                    IsLocalizerIndexer(metadata, MetadataTokens.EntityHandle(BitConverter.ToInt32(code, at))))
                    texts.Add(literal);
                literal = operation.OperandType == OperandType.InlineString
                    ? metadata.GetUserString(MetadataTokens.UserStringHandle(BitConverter.ToInt32(code, at) & 0xFFFFFF))
                    : null;
                at += operation.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(code, at),
                    _ => 4
                };
            }
        }
    }

    private static bool IsLocalizerIndexer(MetadataReader metadata, EntityHandle target)
    {
        if (target.Kind != HandleKind.MemberReference) return false;
        var member = metadata.GetMemberReference((MemberReferenceHandle)target);
        return metadata.GetString(member.Name) == "get_Item" && member.Parent.Kind == HandleKind.TypeReference &&
               metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name) == "ILocalizer";
    }
}
