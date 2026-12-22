using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Opti.App.Views;

public partial class HomeView : UserControl
{
    public HomeView() => InitializeComponent();

    // Считаем доступное место после меню и полосы прокрутки, а не физическую ширину экрана.
    // Меняется только число колонок: при переносе фокус и выбранная карточка остаются на месте.
    private void OnCardAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not UniformGrid grid) return;
        const double minTileWidth = 316;
        bool wide = e.NewSize.Width >= minTileWidth * 2;
        // Из отчёта и истории может быть доступна только одна ссылка: растягиваем её на всю строку.
        bool autoRow = wide && ReferenceEquals(grid, ResultLinks);
        int rows = autoRow ? 1 : 0;
        int columns = autoRow ? 0 : wide ? 2 : 1;
        if (grid.Rows != rows) grid.Rows = rows;
        if (grid.Columns != columns) grid.Columns = columns;
    }
}
