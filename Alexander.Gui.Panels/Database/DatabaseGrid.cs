using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace Alexander.Gui.Panels.Database;

// The rows of the panel's plain lists (the References tab's relations). The tables - Table tab, attached
// tables, search results - are TableViews (Shared\TableView.cs), not this.
internal static class DatabaseGrid {
	private static Style? rowStyle;

	// A row of the list: no extra padding or height, its content stretched.
	public static Style RowStyle => rowStyle ??= (Style)XamlReader.Load(
		"""
		<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ListViewItem">
			<Setter Property="MinHeight" Value="26" />
			<Setter Property="Padding" Value="0" />
			<Setter Property="HorizontalContentAlignment" Value="Stretch" />
			<Setter Property="VerticalContentAlignment" Value="Center" />
		</Style>
		""");

	// A list row holding content: sized here as well as by RowStyle (a ListViewItem put in a list by hand
	// may not be given the list's item style).
	public static ListViewItem Item(UIElement content, object? tag = null) {
		return new ListViewItem {
			Content = content,
			Tag = tag,
			MinHeight = 26,
			Padding = new Thickness(0),
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Center
		};
	}
}
