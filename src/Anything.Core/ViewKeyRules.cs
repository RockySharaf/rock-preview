namespace Anything.Core;

/// <summary>What a key in the folder view asks Rock Preview to do itself.</summary>
public enum ViewKeyAction { None, Delete, Paste }

/// <summary>The folder view's keys Rock Preview runs itself: the view's own run the whole delete or paste on the window's thread.</summary>
public static class ViewKeyRules
{
    const int VkDelete = 0x2E, VkInsert = 0x2D, VkV = 0x56;

    /// <summary>
    /// Delete and Shift+Delete delete (Shift, read again by the shell, makes it permanent); Ctrl+V and Shift+Insert
    /// paste. Everything else (Ctrl+Delete, Ctrl+D, V for type-ahead, Ctrl+Insert...) stays the view's.
    /// </summary>
    public static ViewKeyAction ForKey(int keyCode, bool control, bool shift, bool alt) => keyCode switch
    {
        VkDelete when !control && !alt => ViewKeyAction.Delete,
        VkV when control && !shift && !alt => ViewKeyAction.Paste,
        VkInsert when shift && !control && !alt => ViewKeyAction.Paste,
        _ => ViewKeyAction.None,
    };
}
