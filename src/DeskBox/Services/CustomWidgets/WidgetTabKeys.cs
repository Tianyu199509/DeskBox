using System.Globalization;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>Tabs store the same key in renderer events, initial bindings and preview actions.</summary>
internal static class WidgetTabKeys
{
    internal static string Key(CustomWidgetNodeSpec tabs,int i)
    {
        var child=tabs.Children[i];
        return !string.IsNullOrWhiteSpace(child.Id) ? child.Id! :
            !string.IsNullOrWhiteSpace(child.Value) ? child.Value! :
            i<tabs.Options.Count && !string.IsNullOrWhiteSpace(tabs.Options[i].Value)
                ? tabs.Options[i].Value : i.ToString(CultureInfo.InvariantCulture);
    }

    internal static int Find(CustomWidgetNodeSpec tabs,string? value)
    {
        if(string.IsNullOrWhiteSpace(value))return -1;
        int alias=-1;
        for(int i=0;i<tabs.Children.Count;i++)
        {
            if(string.Equals(value,Key(tabs,i),StringComparison.OrdinalIgnoreCase))return i;
            if(string.Equals(tabs.Children[i].Value,value,StringComparison.OrdinalIgnoreCase) ||
                i<tabs.Options.Count && string.Equals(tabs.Options[i].Value,value,StringComparison.OrdinalIgnoreCase))
                alias=alias==-1?i:-2;
        }
        if(int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out int index) && index<tabs.Children.Count)
            return index;
        return alias>=0 ? alias : -1;
    }
}
