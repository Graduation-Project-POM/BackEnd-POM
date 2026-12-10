using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using MIO.Core.Settings;
using MIO.Infrastructure.Media;

namespace MIO.API.Media;

/// <summary>
/// Replaces stored image references in responses with short-lived delivery links (Phase 5,
/// OD-19). Runs for every controller result, after the action has applied its own access
/// rules, so a link is only ever created for data the caller was already allowed to
/// receive. Properties are found by MediaReferenceAttribute; nothing else is rewritten.
///
/// * Anonymous callers never get a link (OD-27; no anonymous endpoint returns media).
/// * A value that is not a registered, confirmed upload bound to one of the property's kinds
///   (legacy values, OD-66) becomes null / "" — it is preserved in the database but not served.
/// * A response carrying links is marked "Cache-Control: no-store" so shared caches keep none.
/// </summary>
public sealed class MediaLinkResultFilter(MediaService media) : IAsyncResultFilter
{
    private sealed record Site(object Target, PropertyInfo Property, MediaReferenceAttribute Attribute, string? Value);

    private static readonly ConcurrentDictionary<Type, (PropertyInfo Prop, MediaReferenceAttribute? Attr)[]> Properties = new();

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: { } value })
        {
            var sites = new List<Site>();
            Collect(value, sites, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
            if (sites.Count > 0)
            {
                var authenticated = context.HttpContext.User.Identity?.IsAuthenticated == true;
                var loaded = authenticated
                    ? await media.LoadAsync(sites.Where(s => s.Value != null).Select(s => s.Value!))
                    : new Dictionary<string, (MIO.Core.Entities.MediaUpload, string?)>();
                var anyLink = false;
                foreach (var site in sites)
                {
                    string? link = null;
                    if (site.Value != null && loaded.TryGetValue(site.Value, out var entry) &&
                        entry.Item1.AttachedKind is { } kind && site.Attribute.Kinds.Contains(kind))
                        link = entry.Item2;
                    anyLink |= link != null;
                    site.Property.SetValue(site.Target, link ?? (site.Attribute.EmptyStringWhenMissing ? string.Empty : null));
                }
                if (anyLink)
                {
                    context.HttpContext.Response.Headers.CacheControl = "no-store, private";
                    context.HttpContext.Response.Headers.Pragma = "no-cache";
                }
            }
        }
        await next();
    }

    private static void Collect(object? node, List<Site> sites, HashSet<object> seen, int depth)
    {
        if (node == null || depth > 16) return;
        var type = node.GetType();
        if (type.IsPrimitive || type.IsEnum || node is string or decimal or DateTime or DateTimeOffset or Guid or TimeSpan) return;
        if (!seen.Add(node)) return;

        if (node is IDictionary dictionary)
        {
            foreach (var item in dictionary.Values) Collect(item, sites, seen, depth + 1);
            return;
        }
        if (node is IEnumerable sequence)
        {
            foreach (var item in sequence) Collect(item, sites, seen, depth + 1);
            return;
        }
        if (!IsApplicationType(type)) return;

        foreach (var (prop, attr) in Properties.GetOrAdd(type, Describe))
        {
            if (attr != null)
            {
                // Fail closed: a marked property that cannot be rewritten must not go out as stored.
                if (prop.PropertyType != typeof(string) || !prop.CanWrite)
                    throw new InvalidOperationException($"{type.Name}.{prop.Name} is marked as a media reference but cannot be rewritten.");
                sites.Add(new Site(node, prop, attr, prop.GetValue(node) as string));
            }
            else
            {
                Collect(prop.GetValue(node), sites, seen, depth + 1);
            }
        }
    }

    private static bool IsApplicationType(Type type) =>
        (type.Namespace?.StartsWith("MIO", StringComparison.Ordinal) ?? false) ||
        type.Name.Contains("AnonymousType", StringComparison.Ordinal);

    private static (PropertyInfo, MediaReferenceAttribute?)[] Describe(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead)
            .Where(p => !p.PropertyType.IsPrimitive && !p.PropertyType.IsEnum || p.GetCustomAttribute<MediaReferenceAttribute>() != null)
            .Select(p => (p, p.GetCustomAttribute<MediaReferenceAttribute>()))
            .ToArray();
}
