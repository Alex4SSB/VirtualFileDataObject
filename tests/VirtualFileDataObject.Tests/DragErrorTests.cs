#nullable enable

using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Windows;
using HRESULT = Vanara.PInvoke.HRESULT;

namespace VirtualFiles.Tests;

// A hook's exception can't cross OLE's native frames, which would end the process: the drag is canceled, and
// DoDragDrop rethrows it once OLE returns. OLE's drag loop needs real input, so the callbacks are called directly.
[TestClass]
public class DragErrorTests
{
    private sealed class ThrowingDataObject : VirtualFileDataObject
    {
        protected override void OnQueryContinueDrag(HRESULT result) => throw new InvalidOperationException("continue failed");

        protected override DragDropEffects AdjustFeedbackEffect(DragDropEffects effect) => throw new InvalidOperationException("feedback failed");
    }

    private const uint LeftButton = 1; // MK_LBUTTON

    [TestMethod]
    public void QueryContinueDragCancelsOnAHookException()
    {
        ThrowingDataObject vfdo = new();
        VirtualFileDataObject.DropSource source = new(vfdo);

        Assert.AreEqual((int)HRESULT.DRAGDROP_S_CANCEL, source.QueryContinueDrag(0, LeftButton));

        var error = Assert.ThrowsExactly<InvalidOperationException>(vfdo.RethrowDragError);
        Assert.AreEqual("continue failed", error.Message);
    }

    // The first exception is kept; later callbacks only end the drag
    [TestMethod]
    public void GiveFeedbackKeepsTheFirstException()
    {
        ThrowingDataObject vfdo = new();
        VirtualFileDataObject.DropSource source = new(vfdo);

        Assert.AreEqual((int)HRESULT.DRAGDROP_S_USEDEFAULTCURSORS, source.GiveFeedback((uint)DragDropEffects.Copy));
        Assert.AreEqual((int)HRESULT.DRAGDROP_S_CANCEL, source.QueryContinueDrag(0, LeftButton));

        var error = Assert.ThrowsExactly<InvalidOperationException>(vfdo.RethrowDragError);
        Assert.AreEqual("feedback failed", error.Message);
    }
}
