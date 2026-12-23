using System.Runtime.InteropServices;
using Anything.Core;

namespace Anything.Tests;

/// <summary>The list's notices are read where Windows puts their fields (commctrl.h, 64-bit).</summary>
public sealed class ListNoticesTests
{
    [Fact]
    public void Each_field_of_a_changed_row_is_read_from_its_own_place()
    {
        nint notice = Marshal.AllocHGlobal(64);
        try
        {
            Marshal.WriteInt64(notice, 0, 0x1111);        // hdr.hwndFrom
            Marshal.WriteInt64(notice, 8, 0x2222);        // hdr.idFrom
            Marshal.WriteInt32(notice, 16, -101);         // hdr.code: LVN_ITEMCHANGED
            Marshal.WriteInt32(notice, 20, 0x5A5A5A5A);   // padding
            Marshal.WriteInt32(notice, 24, 37);           // iItem
            Marshal.WriteInt32(notice, 28, 0);            // iSubItem
            Marshal.WriteInt32(notice, 32, 3);            // uNewState: selected and focused
            Marshal.WriteInt32(notice, 36, 1);            // uOldState: focused

            var change = Marshal.PtrToStructure<RowChangeNotice>(notice);

            Assert.Equal(-101, change.Header.Code);
            Assert.Equal(37, change.Item);
            Assert.Equal(3u, change.NewState);
            Assert.Equal(1u, change.OldState);
        }
        finally { Marshal.FreeHGlobal(notice); }
    }

    [Fact]
    public void Each_field_of_a_tooltip_question_is_read_from_its_own_place()
    {
        nint notice = Marshal.AllocHGlobal(64);
        try
        {
            Marshal.WriteInt64(notice, 0, 0x1111);        // hdr.hwndFrom
            Marshal.WriteInt64(notice, 8, 0x2222);        // hdr.idFrom
            Marshal.WriteInt32(notice, 16, -158);         // hdr.code: LVN_GETINFOTIPW
            Marshal.WriteInt32(notice, 20, 0x5A5A5A5A);   // padding: whatever was on the stack
            Marshal.WriteInt32(notice, 24, 1);            // dwFlags: LVGIT_UNFOLDED
            Marshal.WriteInt32(notice, 28, 0x5A5A5A5A);   // padding
            Marshal.WriteInt64(notice, 32, 0x7FF612345678); // pszText
            Marshal.WriteInt32(notice, 40, 1024);         // cchTextMax
            Marshal.WriteInt32(notice, 44, 37);           // iItem
            Marshal.WriteInt32(notice, 48, 2);            // iSubItem
            Marshal.WriteInt64(notice, 56, 0x3333);       // lParam

            var tip = Marshal.PtrToStructure<InfoTipNotice>(notice);

            Assert.Equal(64, Marshal.SizeOf<InfoTipNotice>());
            Assert.Equal((nint)0x1111, tip.Header.HwndFrom);
            Assert.Equal((nuint)0x2222, tip.Header.IdFrom);
            Assert.Equal(-158, tip.Header.Code);
            Assert.Equal(1u, tip.Flags);
            Assert.Equal(0x7FF612345678L, tip.Text);
            Assert.Equal(1024, tip.TextMax);
            Assert.Equal(37, tip.Item);
            Assert.Equal(2, tip.SubItem);
            Assert.Equal((nint)0x3333, tip.LParam);
        }
        finally { Marshal.FreeHGlobal(notice); }
    }
}
