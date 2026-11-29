using System.Text.Json.Nodes;
using JsonInsight.Editing;
using JsonInsight.Promote;
using JsonInsight.ViewModels;

namespace JsonInsight.Tests;

/// <summary>
/// Export keys: the tier with its values emptied by type and its keys kept. In the sample-files
/// collection because the last test opens the sample tiers through a <see cref="MainVm"/>.
/// </summary>
[Collection("sample-files")]
public sealed class KeySkeletonTests
{
    private static string Skeleton(string json) =>
        OrdinalJsonWriter.SerializeCompactToText(KeySkeleton.Of(JsonNode.Parse(json))!);

    [Fact]
    public void Scalars_become_their_types_empty_value()
    {
        Assert.Equal(
            """{"a":"","b":0,"c":0,"d":false,"e":false,"f":null}""",
            Skeleton("""{"a":"secret","b":42,"c":1.5,"d":true,"e":false,"f":null}"""));
    }

    [Fact]
    public void Nested_objects_keep_every_key()
    {
        Assert.Equal(
            """{"Outer":{"Inner":{"Token":""},"Port":0}}""",
            Skeleton("""{"Outer":{"Inner":{"Token":"abc"},"Port":8080}}"""));
    }

    [Fact]
    public void Scalar_arrays_become_empty()
    {
        Assert.Equal("""{"Hosts":[],"None":[]}""", Skeleton("""{"Hosts":["a","b"],"None":[]}"""));
    }

    [Fact]
    public void Object_arrays_become_one_item_with_the_union_of_keys()
    {
        Assert.Equal(
            """{"Items":[{"Name":"","Port":0,"Tls":false}]}""",
            Skeleton("""{"Items":[{"Name":"x","Port":1},{"Name":"y","Tls":true}]}"""));
    }

    [Fact]
    public void Nested_arrays_merge_recursively()
    {
        Assert.Equal(
            """{"Rows":[{"Cells":[{"A":"","B":0}]}]}""",
            Skeleton("""{"Rows":[{"Cells":[{"A":"1"}]},{"Cells":[{"B":2}]}]}"""));
    }

    [Fact]
    public void The_source_document_is_not_changed()
    {
        var source = JsonNode.Parse("""{"Items":[{"Name":"x"},{"Port":1}]}""")!;
        var before = source.ToJsonString();

        KeySkeleton.Of(source);

        Assert.Equal(before, source.ToJsonString());
    }

    [Fact]
    public void Export_writes_every_key_of_the_tier_and_none_of_its_string_values()
    {
        var main = new MainVm(vaultAtStartup: false);
        main.Seed(new SampleFiles().Documents);
        var vm = main.JsonEditor!;
        var working = vm.Editor!.Working;

        var path = Path.Combine(Path.GetTempPath(), $"keys-{Guid.NewGuid():N}.json");
        try
        {
            vm.ExportKeysTo(path);
            var exported = JsonNode.Parse(File.ReadAllText(path))!;

            // The writer sorts keys, so the order differs from the merge's; the set must not.
            Assert.Equal(
                KeyPaths(KeySkeleton.Of(working)).Order(StringComparer.Ordinal),
                KeyPaths(exported).Order(StringComparer.Ordinal));
            Assert.NotEmpty(KeyPaths(exported));

            Assert.NotEmpty(StringValues(working).Where(v => v.Length > 0));
            Assert.All(StringValues(exported), v => Assert.Equal(string.Empty, v));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static List<string> KeyPaths(JsonNode? node, string prefix = "")
    {
        var paths = new List<string>();
        if (node is JsonObject obj)
        {
            foreach (var (key, child) in obj)
            {
                var path = prefix.Length == 0 ? key : $"{prefix}:{key}";
                paths.Add(path);
                paths.AddRange(KeyPaths(child, path));
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                paths.AddRange(KeyPaths(array[i], $"{prefix}[{i}]"));
            }
        }

        return paths;
    }

    private static IEnumerable<string> StringValues(JsonNode? node) => node switch
    {
        JsonObject obj => obj.SelectMany(p => StringValues(p.Value)),
        JsonArray array => array.SelectMany(StringValues),
        JsonValue value when value.TryGetValue<string>(out var s) => [s],
        _ => [],
    };
}
