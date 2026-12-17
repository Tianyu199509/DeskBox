#if DESKBOX_NATIVE_AOT
namespace DeskBox.Models;

// The first non-empty File Widget AOT surface needs runtime DataTemplate
// bindings for the concrete item type. Keep this provider to the properties
// consumed by FileItemSurface.
[WinRT.GeneratedBindableCustomProperty([
    nameof(FallbackGlyph),
    nameof(FallbackIconVisibility),
    nameof(FullPath),
    nameof(Icon),
    nameof(IconVisibility),
    nameof(Name),
    nameof(SizeText),
    nameof(DateText),
    nameof(TypeText),
    nameof(ContentText),
    nameof(SecondaryInfo)
], [])]
public partial class WidgetItem
{
}
#endif
