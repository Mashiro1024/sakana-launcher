using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace Sakana.App.Controls;

public sealed class ClassicFolderSplitter : Grid
{
    public ClassicFolderSplitter()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }
}
