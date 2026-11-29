using System.Text.Json;
using System.Text.Json.Nodes;

namespace JsonInsight.Editing;

/// <summary>
/// A document with every value taken out and the keys left: the shape of a tier, safe to hand to
/// someone who should see what is configured but not what it is configured to.
///
/// <para>
/// Each scalar becomes its type's empty value — <c>""</c>, <c>0</c>, <c>false</c> — rather than
/// <c>null</c>, so the result still says which keys are strings, numbers and switches, and still
/// binds to the same options classes. A JSON <c>null</c> stays <c>null</c>: it has no type to keep.
/// </para>
///
/// <para>
/// An array of scalars becomes <c>[]</c>: its items are values, and there is no key in them to keep.
/// An array holding objects or arrays becomes one item, the merge of all of them, so a key that only
/// the third entry has still appears. Keeping every item would repeat the same shape once per entry,
/// and keeping only the first would drop the keys the others add.
/// </para>
/// </summary>
public static class KeySkeleton
{
    public static JsonNode? Of(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => OfObject(obj),
        JsonArray array => OfArray(array),
        JsonValue value => OfValue(value),
        _ => null,
    };

    private static JsonObject OfObject(JsonObject obj)
    {
        var result = new JsonObject();
        foreach (var (key, child) in obj)
        {
            result[key] = Of(child);
        }

        return result;
    }

    private static JsonArray OfArray(JsonArray array)
    {
        JsonNode? merged = null;
        foreach (var item in array)
        {
            if (item is JsonObject or JsonArray)
            {
                merged = Merge(merged, Of(item));
            }
        }

        return merged is null ? [] : [merged];
    }

    private static JsonNode OfValue(JsonValue value) => value.GetValueKind() switch
    {
        JsonValueKind.String => JsonValue.Create(string.Empty),
        JsonValueKind.Number => JsonValue.Create(0),
        JsonValueKind.True or JsonValueKind.False => JsonValue.Create(false),
        // Anything else a JsonValue can hold is not one of the JSON scalar kinds above; an empty
        // string is the least surprising stand-in.
        _ => JsonValue.Create(string.Empty),
    };

    /// <summary>
    /// Folds one array item's skeleton into the ones before it. Objects take the union of their keys,
    /// recursively; where two items disagree on a key's kind, the first one seen wins.
    /// </summary>
    private static JsonNode? Merge(JsonNode? into, JsonNode? next)
    {
        if (into is null)
        {
            return next;
        }

        if (into is JsonObject target && next is JsonObject source)
        {
            // Detach first: a node can only have one parent, and the source is thrown away anyway.
            foreach (var key in source.Select(p => p.Key).ToList())
            {
                var child = source[key];
                source.Remove(key);
                target[key] = target.ContainsKey(key) ? Merge(target[key]?.DeepClone(), child) : child;
            }

            return target;
        }

        if (into is JsonArray left && next is JsonArray right)
        {
            if (left.Count == 0 && right.Count > 0)
            {
                var item = right[0];
                right.RemoveAt(0);
                left.Add(item);
            }
            else if (left.Count > 0 && right.Count > 0)
            {
                var item = right[0];
                right.RemoveAt(0);
                left[0] = Merge(left[0]?.DeepClone(), item);
            }

            return left;
        }

        return into;
    }
}
