using Uno.UI.Hosting;

namespace Alexander.Gui;

// Desktop entry point. Uno picks the first host that works on the
// machine it's running on: X11 or the Linux framebuffer, macOS, or Win32.
internal static class Program {
	[STAThread]
	public static void Main(string[] args) {
		// A layout imported last time (File > Import layout) takes the place of the current one, before anything reads it (Gui.LayoutBundle.cs).
		LayoutTransfer.ApplyPendingAtStart();

		// A see-through window (Settings > See-through) on Uno 6.7's Win32 host leaves stale pixels
		// with the GPU renderers (unoplatform/uno#24926): with a backdrop on, draw in software.
		// Decided at start, so changing the backdrop shows its best after the next restart.
		try {
			if (GuiStore.LoadSettings().Backdrop != "none") {
				Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnWin32 = false;
				Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnWin32 = false;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
		}

		var host = UnoPlatformHostBuilder.Create()
			.App(() => new App())
			.UseX11()
			.UseLinuxFrameBuffer()
			.UseMacOS()
			.UseWin32()
			.Build();
		
		host.Run();
	}
}
