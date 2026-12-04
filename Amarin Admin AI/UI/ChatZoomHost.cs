using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Amarin.UI
{
    /// <summary>
    /// Прослойка между прокруткой чата и лентой сообщений: увеличивает нарисованное, не трогая
    /// раскладку.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Публичный — ради разметки: лента заводится в <c>MainWindow.xaml</c>, а оттуда виден только
    /// публичный тип. Тем же и <see cref="SmoothScroll"/> с <see cref="RoundedClip"/>.
    /// </para>
    /// <para>
    /// После жеста хост сообщает прокрутке увеличенную высоту. Пока лупа едет, матрица
    /// меняет масштаб и смещение за один раз, не запуская раскладку ленты. Ребёнок всегда
    /// меряется в прежней ширине, поэтому текст не переносится заново.
    /// </para>
    /// <para>
    /// Горизонталь хост не отдаёт прокрутке: у ленты <c>HorizontalScrollBarVisibility</c> остаётся
    /// <c>Disabled</c>, и приближённое полотно ездит вбок через <see cref="PanX"/>.
    /// </para>
    /// </remarks>
    public sealed class ChatZoomHost : Decorator
    {
        /// <summary>Дальше трёхкратного увеличивать нечего: читают текст, а не разглядывают пиксели.</summary>
        public const double MaxScale = 3.0;

        private readonly MatrixTransform _view = new();
        private double _layoutScale = 1.0;

        public ChatZoomHost()
        {
            RenderTransform = _view;
            RenderTransformOrigin = new Point(0, 0);

            // Обрезает ScrollContentPresenter у ленты. Своя обрезка срезала бы всё, что вылезло
            // за увеличенную ширину, — то есть ровно то, ради чего есть PanX.
            ClipToBounds = false;
        }

        /// <summary>
        /// Высота ленты без лупы, по последнему измерению.
        /// </summary>
        /// <remarks>
        /// Нужна снаружи: <c>ExtentHeight</c> публикуется только в конце прохода раскладки, и
        /// внутри кадра, в котором масштаб уже поменялся, он ещё старый. Тот, кто считает, докуда
        /// можно домотать, обязан брать высоту отсюда.
        /// </remarks>
        public double DocumentHeight { get; private set; }

        /// <summary>Масштаб, по которому прокрутка считает высоту и смещение ленты.</summary>
        public double Scale
        {
            get => _layoutScale;
            set
            {
                var scale = Math.Clamp(value, 1.0, MaxScale);
                CommitZoomScale(scale);
                ShowZoom(scale, PanX, 0);
            }
        }

        /// <summary>Сдвиг приближённого полотна вбок. Ноль — левый край на месте.</summary>
        /// <remarks>Только отрисовка: раскладку не трогает, поэтому и кадр не стоит ничего.</remarks>
        public double PanX
        {
            get => _view.Matrix.OffsetX;
            set
            {
                var matrix = _view.Matrix;
                if (matrix.OffsetX == value)
                {
                    return;
                }

                matrix.OffsetX = value;
                _view.Matrix = matrix;
            }
        }

        internal void ShowZoom(double scale, double panX, double translateY) =>
            _view.Matrix = new Matrix(scale, 0, 0, scale, panX, translateY);

        internal void CommitZoomScale(double scale)
        {
            if (_layoutScale == scale)
            {
                return;
            }

            _layoutScale = scale;
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size constraint)
        {
            if (Child is null)
            {
                DocumentHeight = 0;
                return default;
            }

            // Ширина — всегда неувеличенная: именно она и не даёт тексту перенестись заново.
            // Бесконечность сюда прийти не должна, но вернуть её наружу — исключение раскладки.
            var width = double.IsInfinity(constraint.Width) ? 0 : constraint.Width;
            Child.Measure(new Size(width, double.PositiveInfinity));
            DocumentHeight = Child.DesiredSize.Height;
            return new Size(width, DocumentHeight * _layoutScale);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (Child is null)
            {
                return finalSize;
            }

            // Не просто DesiredSize: на коротком чате презентер растягивал ленту на всю видимую
            // высоту, и без этого она схлопнулась бы к своему содержимому.
            var height = Math.Max(Child.DesiredSize.Height, finalSize.Height / _layoutScale);
            Child.Arrange(new Rect(0, 0, finalSize.Width, height));
            return finalSize;
        }
    }
}
