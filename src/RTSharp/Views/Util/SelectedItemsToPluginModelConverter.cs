using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Avalonia.Data.Converters;

using RTSharp.Models;

namespace RTSharp.Views.Util;

public class SelectedItemsToPluginModelConverter : IValueConverter
{
    public static readonly SelectedItemsToPluginModelConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is System.Collections.IEnumerable items) {
            var selected = items.OfType<Torrent>().ToArray();

            var grouped = selected.Where(x => x.IsGroup).SelectMany(x => x.Members!).ToHashSet(ReferenceEqualityComparer.Instance);

            var ret = new List<RTSharp.Shared.Abstractions.Torrent>();
            foreach (var t in selected) {
                if (t.IsGroup) {
                    // copy
                    var group = t.Members!.Select(x => x.ToPluginModel()).ToArray();
                    foreach (var member in group)
                        member.Group = group;
                    ret.AddRange(group);
                } else if (!grouped.Contains(t))
                    ret.Add(t.GetPluginModel());
            }
            return ret.AsReadOnly();
        }
        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Avalonia.Data.BindingOperations.DoNothing;
}