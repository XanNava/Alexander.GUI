using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui;

// Acrylic with its tint taken out (Settings > See-through > clear): the same blur, but
// DesktopAcrylicController's TintOpacity and LuminosityOpacity at 0 - Windows' stock acrylic
// comes with a dark tint of its own, which is why it never went clear. An experiment: whether
// Uno's Win32 host honours the controller's values or only switches the material on.
internal sealed class ClearAcrylicBackdrop : SystemBackdrop {
	private DesktopAcrylicController? controller;

	protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot) {
		base.OnTargetConnected(connectedTarget, xamlRoot);

		controller = new DesktopAcrylicController {
			TintOpacity = 0f,
			LuminosityOpacity = 0f
		};

		controller.AddSystemBackdropTarget(connectedTarget);
		controller.SetSystemBackdropConfiguration(GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot));
	}

	protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget) {
		base.OnTargetDisconnected(disconnectedTarget);
		controller?.RemoveSystemBackdropTarget(disconnectedTarget);
		controller?.Dispose();
		controller = null;
	}
}
