using System;
using System.Globalization;
using System.IO;
using System.Printing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;

namespace LineProductionWPF
{
    /// <summary>
    /// Prints a 6 × 9 cm box label whenever a box is completed, on the printer chosen in Pengaturan
    /// (AppSettings.PrinterName), or the Windows default printer when none is chosen.
    /// </summary>
    public static class BoxLabelPrinter
    {
        // Label physical size: 9 cm wide × 6 cm tall (landscape).
        // 1 cm ≈ 37.795 WPF device-independent pixels (96 dpi).
        private const double CmToPx = 96.0 / 2.54;
        private const double LabelWidth = 9.0 * CmToPx;   // ≈ 340 px
        private const double LabelHeight = 6.0 * CmToPx;   // ≈ 227 px

        // Sub Assy prints on a 75 mm thermal roll (POS-80 with cutter), one label = 75 x 55 mm: the same layout, made a
        // bit taller than 90 x 60 and scaled to the roll width.
        private const double RollWidth = 7.5 * CmToPx;
        private const double RollLength = 5.5 * CmToPx;
        private const double SubAssyHeight = LabelWidth * 55.0 / 75.0;

        // Manual fine-tune (mm) applied after the driver offset correction.
        // Positive Y moves the print DOWN, negative moves it UP. Leave 0 unless still off.
        private const double NudgeXMm = 0.0;
        private const double NudgeYMm = 0.0;


        /// <summary>Outcome of a print attempt.</summary>
        public enum PrintResult
        {
            Printed,
            /// <summary>No printer (chosen one not installed / no default), or it is offline / paused / in error.</summary>
            PrinterNotReady,
            /// <summary>The driver's paper is not 90 x 60 mm (Sub Assy: not a 75 / 80 mm roll), so the label was not printed.</summary>
            PaperMismatch,
            /// <summary>Printing threw an error.</summary>
            Failed
        }

        /// <summary>Short Indonesian text for a non-printed result, for the status bar / grid.</summary>
        public static string Describe(PrintResult r) => r switch
        {
            PrintResult.Printed => "Tercetak",
            PrintResult.PrinterNotReady => "Printer tidak siap",
            PrintResult.PaperMismatch => "Ukuran kertas salah",
            _ => "Gagal cetak"
        };

        /// <summary>
        /// Prints a box label. Never throws, so a print failure never breaks scanning.
        /// With <paramref name="askOnPaperMismatch"/> false (auto-print) a wrong paper size is skipped
        /// without any popup; with true (Cetak Ulang) the operator is asked whether to print anyway.
        /// </summary>
        public static PrintResult Print(
            string customer,
            string model,
            string jobNo,
            string partNumber,
            string productName,
            int qtyPerBox,
            string boxSerial,
            string lineName,
            DateTime prodDate,
            string checkerName,
            bool askOnPaperMismatch = false,
            bool qrModelPartNumber = false,
            bool sparePart = false,
            bool trial = false,
            bool subAssy = false,
            string posisiPart = "",
            string note = "")
        {
            Monitor.Enter(PrintLock);   // one label at a time, whichever thread prints (released in finally)
            LastPrinterName = null;
            try
            {
                var queue = GetLabelPrintQueue();
                if (queue == null) return PrintResult.PrinterNotReady;
                LastPrinterName = queue.FullName;
                if (!IsReady(queue)) return PrintResult.PrinterNotReady;

                var dialog = new PrintDialog { PrintQueue = queue };

                var expected = new Size(LabelWidth, LabelHeight);
                Size pageSize = expected;
                bool sizeChanged = false;
                // Sub Assy keeps the roll width set in the driver and asks it for a 55 mm long page.
                PrintTicket? ticket = subAssy
                    ? PrepareRollTicket(queue)
                    : PrepareTicket(queue, expected, out pageSize, out sizeChanged);
                if (ticket != null)
                    dialog.PrintTicket = ticket;

                if (subAssy && ticket?.PageMediaSize?.Width is double rollWidth)
                {
                    pageSize = new Size(rollWidth, ticket.PageMediaSize.Height ?? 0);
                    sizeChanged = !IsRollWidth(rollWidth * 25.4 / 96.0);
                }

                if (sizeChanged)
                {
                    if (!askOnPaperMismatch) return PrintResult.PaperMismatch;

                    string wanted = subAssy ? "kertas roll lebar 75 mm" : "90 x 60 mm";
                    string msg = string.Format(CultureInfo.CurrentCulture,
                        "Driver printer memakai ukuran kertas {0:0.#} x {1:0.#} mm, bukan {2}.\n\n" +
                        "Atur ukuran kertas di Printer Preferences menjadi {2} supaya hasil tidak terpotong.\n\nTetap cetak?",
                        pageSize.Width * 25.4 / 96.0, pageSize.Height * 25.4 / 96.0, wanted);
                    if (MessageBox.Show(msg, "Ukuran kertas berbeda", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                        return PrintResult.PaperMismatch;
                }

                // Read the printer's actual printable area before building/scaling.
                double targetW = dialog.PrintableAreaWidth > 0 ? dialog.PrintableAreaWidth : LabelWidth;
                double targetH = dialog.PrintableAreaHeight > 0 ? dialog.PrintableAreaHeight : LabelHeight;
                if (subAssy)
                {
                    // never wider than the paper; the height follows the 75 x 55 shape
                    targetW = Math.Min(dialog.PrintableAreaWidth > 0 ? dialog.PrintableAreaWidth : RollWidth, RollWidth);
                    targetH = targetW * SubAssyHeight / LabelWidth;
                }

                var visual = BuildLabel(
                    customer, model, jobNo, partNumber, productName,
                    qtyPerBox, boxSerial, lineName, prodDate, checkerName, qrModelPartNumber, sparePart, trial, subAssy, posisiPart, note);

                // If the printer's printable area is portrait (taller than wide),
                // rotate the 90x60mm landscape label 90° so it fills the page without top/bottom whitespace.
                if (targetW < targetH)
                    visual.LayoutTransform = new RotateTransform(90);

                // Wrap in a Viewbox sized to the printer's printable area so it fills the label cleanly.
                var container = new Viewbox
                {
                    Width = targetW,
                    Height = targetH,
                    Stretch = Stretch.Uniform,
                    Child = visual
                };
                container.Measure(new Size(targetW, targetH));
                container.Arrange(new Rect(0, 0, targetW, targetH));
                container.UpdateLayout();

                // Rasterize at 203 DPI (thermal label printer native DPI) so the driver
                // receives a crisp 1:1 bitmap with no XPS vector issues.
                const double dpi = 203.0;
                int pxWidth = (int)Math.Ceiling(targetW * dpi / 96.0);
                int pxHeight = (int)Math.Ceiling(targetH * dpi / 96.0);
                var rtb = new RenderTargetBitmap(pxWidth, pxHeight, dpi, dpi, PixelFormats.Pbgra32);
                rtb.Render(container);
                rtb.Freeze();

                var printImage = new Image
                {
                    Source = rtb,
                    Width = targetW,
                    Height = targetH,
                    Stretch = Stretch.Fill
                };
                RenderOptions.SetBitmapScalingMode(printImage, BitmapScalingMode.NearestNeighbor);
                // PrintVisual draws starting at the driver's imageable-area origin, not the
                // physical page corner. Our image is already sized to the full label, so a
                // non-zero driver top/left margin pushes it down/right and cuts off the bottom.
                // Shift it back by that origin so the label lands exactly on the sticker.
                double offsetX = 0, offsetY = 0;
                try
                {
                    var area = queue.GetPrintCapabilities(dialog.PrintTicket).PageImageableArea;
                    if (area != null)
                    {
                        offsetX = area.OriginWidth;
                        offsetY = area.OriginHeight;
                    }
                }
                catch { /* driver doesn't report capabilities; assume no offset */ }

                printImage.Measure(new Size(targetW, targetH));
                printImage.Arrange(new Rect(0, 0, targetW, targetH));
                printImage.RenderTransform = new TranslateTransform(
                    -offsetX + NudgeXMm * CmToPx / 10.0,
                    -offsetY + NudgeYMm * CmToPx / 10.0);
                printImage.UpdateLayout();

                dialog.PrintVisual(printImage, "Box Label - " + (boxSerial.Length > 0 ? boxSerial : partNumber));
                return PrintResult.Printed;
            }
            catch (Exception ex)
            {
                // Print failures must not interrupt production scanning; the caller shows the result.
                AppLog.Error("BoxLabelPrinter.Print", ex);
                return PrintResult.Failed;
            }
            finally
            {
                Monitor.Exit(PrintLock);
            }
        }

        private static readonly object PrintLock = new object();

        /// <summary>
        /// Runs a print (a call to <see cref="Print"/> with askOnPaperMismatch false) on its own STA thread, so building the
        /// label and spooling it never blocks the UI thread (scanning goes on). Prints are serialized by PrintLock.
        /// Returns the result and the printer that was used.
        /// </summary>
        public static Task<(PrintResult Result, string? Printer)> PrintOnWorkerThread(Func<PrintResult> print)
        {
            var done = new TaskCompletionSource<(PrintResult, string?)>();
            var thread = new Thread(() =>
            {
                try
                {
                    lock (PrintLock)   // keep LastPrinterName of THIS print (Monitor is re-entrant inside Print)
                    {
                        PrintResult result = print();
                        done.SetResult((result, LastPrinterName));
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Error("BoxLabelPrinter.PrintOnWorkerThread", ex);
                    done.SetResult((PrintResult.Failed, null));
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return done.Task;
        }

        private static bool IsReady(PrintQueue queue)
        {
            try
            {
                queue.Refresh();
                return !(queue.IsOffline || queue.IsPaused || queue.IsInError ||
                         queue.IsNotAvailable || queue.IsPaperJammed || queue.IsOutOfPaper ||
                         queue.IsDoorOpened || queue.NeedUserIntervention);
            }
            catch
            {
                return true;   // status unknown: try printing and let PrintVisual report a failure
            }
        }

        private static FrameworkElement BuildLabel(
            string customer, string model, string jobNo,
            string partNumber, string productName,
            int qtyPerBox, string boxSerial, string lineName, DateTime prodDate,
            string checkerName, bool qrModelPartNumber, bool sparePart, bool trial, bool subAssy, string posisiPart, string note)
        {
            var borderBrush = Brushes.Black;
            // Sub Assy is scaled down to the roll: thicker lines so they do not print dotted
            double lineThickness = subAssy ? 2 : 1.5;

            double height = subAssy ? SubAssyHeight : LabelHeight;

            var root = new Border
            {
                Width = LabelWidth,
                Height = height,
                Background = Brushes.White,
                // safe print margin so borders are never cut off; a roll already has unprinted edges, so Sub Assy needs less
                Padding = subAssy ? new Thickness(2) : new Thickness(8, 6, 8, 6)
            };

            var frame = new Border
            {
                Background = Brushes.White,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(lineThickness)
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                      // 0: Customer
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                      // 1: Model/JobNo | PartNumber/ProductName
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 2: QTY/Date | QR | Line/Lot#
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                      // 3: Footer

            // ── Row 0: Customer ──────────────────────────────────────────────────
            var customerBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, 0, lineThickness),
                Padding = new Thickness(4, 2, 4, 2)
            };
            customerBorder.Child = new TextBlock
            {
                Text = customer,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Black,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetRow(customerBorder, 0);
            if (!subAssy) grid.Children.Add(customerBorder);   // Sub Assy labels have no customer row

            // ── Row 1: Model + Job No | Part Number + Product Name [| QR] ───────
            // The left column has the same 0.28* width as the QTY / Prod Date column of row 2, so the vertical line
            // runs straight from Model/Job No down to Prod Date. The rest (part number [+ QR]) lives in a nested grid.
            var row1 = new Grid();
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.28, GridUnitType.Star) });
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.72, GridUnitType.Star) });
            var row1Right = new Grid();
            row1Right.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (qrModelPartNumber)
                row1Right.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(row1Right, 1);
            row1.Children.Add(row1Right);

            var leftTopBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, lineThickness, lineThickness),
                Padding = new Thickness(4, 2, 4, 2)
            };
            var leftTopStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            leftTopStack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(model) ? "-" : model,
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Black,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(jobNo) && jobNo != "-")
            {
                // one line: a long job no (e.g. NT-0681) is scaled down to the cell width instead of wrapping
                leftTopStack.Children.Add(new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    Margin = new Thickness(0, 1, 0, 0),
                    Child = new TextBlock
                    {
                        Text = jobNo,
                        FontSize = 21,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.Black,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap
                    }
                });
            }
            // Sub Assy: model with position + part under it (320 px label: the left column is about 80 px inside)
            leftTopBorder.Child = subAssy
                ? FitText(80, (string.IsNullOrWhiteSpace(model) ? "-" : model, 17), (posisiPart, 13))
                : leftTopStack;
            Grid.SetColumn(leftTopBorder, 0);
            row1.Children.Add(leftTopBorder);

            var rightTopBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, qrModelPartNumber ? lineThickness : 0, lineThickness),
                Padding = new Thickness(4, 2, 4, 2)
            };
            var rightTopStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            rightTopStack.Children.Add(new TextBlock
            {
                Text = partNumber,
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Black,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(productName))
            {
                rightTopStack.Children.Add(new TextBlock
                {
                    Text = productName,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }
            // Sub Assy: "item code | note" with the item name under it
            rightTopBorder.Child = subAssy
                ? FitText(220, (string.IsNullOrWhiteSpace(note) ? partNumber : partNumber + " | " + note.Trim(), 17), (productName, 12))
                : rightTopStack;
            Grid.SetColumn(rightTopBorder, 0);
            row1Right.Children.Add(rightTopBorder);

            if (qrModelPartNumber)
            {
                var qrTopBorder = new Border
                {
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, 0, lineThickness),
                    Padding = new Thickness(2)
                };
                // Q (~25% damage) with a 1-module blank margin: H would make the modules too small for a 203 dpi printer here.
                var qrElement = MakeQrBitmap(partNumber.Trim(), margin: 0, QRCodeGenerator.ECCLevel.Q, quietModules: 1);
                qrElement.Width = 48;
                qrElement.Height = 48;
                qrTopBorder.Child = qrElement;
                Grid.SetColumn(qrTopBorder, 1);
                row1Right.Children.Add(qrTopBorder);
            }

            if (subAssy) row1.Height = 82;   // fixed, so long texts shrink instead of pushing the QR row down
            Grid.SetRow(row1, 1);
            grid.Children.Add(row1);

            // ── Row 2: [QTY + Prod Date] | [QR] | [Line + Lot # + Blank] ─────────
            var row2 = new Grid();
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.28, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.32, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.40, GridUnitType.Star) });

            // Col 0: QTY (top) + Prod Date (bottom)
            var col0Grid = new Grid();
            col0Grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.64, GridUnitType.Star) });
            col0Grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.36, GridUnitType.Star) });

            var qtyBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, lineThickness, lineThickness),
                Padding = new Thickness(3, 2, 3, 2)
            };
            var qtyGrid = new Grid();
            qtyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            qtyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var qtyLbl = new TextBlock { Text = "QTY", FontSize = 10, FontWeight = FontWeights.Bold };
            Grid.SetRow(qtyLbl, 0);
            qtyGrid.Children.Add(qtyLbl);
            var qtyVal = new TextBlock
            {
                Text = qtyPerBox.ToString(CultureInfo.InvariantCulture),
                FontSize = 32,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(qtyVal, 1);
            qtyGrid.Children.Add(qtyVal);
            qtyBorder.Child = qtyGrid;
            Grid.SetRow(qtyBorder, 0);
            col0Grid.Children.Add(qtyBorder);

            var dateBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, lineThickness, 0),
                Padding = new Thickness(3, 2, 3, 2)
            };
            var dateGrid = new Grid();
            dateGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            dateGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var dateLbl = new TextBlock { Text = "Prod Date", FontSize = 10, FontWeight = FontWeights.Bold };
            Grid.SetRow(dateLbl, 0);
            dateGrid.Children.Add(dateLbl);
            var dateVal = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = prodDate.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture),
                    FontSize = 13,
                    FontWeight = FontWeights.Bold
                }
            };
            Grid.SetRow(dateVal, 1);
            dateGrid.Children.Add(dateVal);
            dateBorder.Child = dateGrid;
            Grid.SetRow(dateBorder, 1);
            col0Grid.Children.Add(dateBorder);

            Grid.SetColumn(col0Grid, 0);
            row2.Children.Add(col0Grid);

            // Col 1: QR Code
            var qrBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, lineThickness, 0),
                Padding = new Thickness(2)
            };
            string qrPayload = boxSerial.Length > 0 ? boxSerial : partNumber;
            qrBorder.Child = MakeQrBitmap(qrPayload, margin: 0, QRCodeGenerator.ECCLevel.H, quietModules: 1);   // H: still reads with ~30% scratched / torn
            Grid.SetColumn(qrBorder, 1);
            row2.Children.Add(qrBorder);

            // Col 2: Line name (top) | [Lot # (left) | Blank (right)] (bottom)
            var col2Grid = new Grid();
            col2Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            col2Grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var lineBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, 0, lineThickness),
                Padding = new Thickness(3, 1, 3, 1)
            };
            // a long line name wraps (and shrinks beyond two lines) instead of being cut off
            var lineText = FitText(118, (string.IsNullOrWhiteSpace(lineName) ? "-" : lineName, 14));
            lineText.MaxHeight = 38;
            lineBorder.Child = lineText;
            Grid.SetRow(lineBorder, 0);
            col2Grid.Children.Add(lineBorder);

            var lotRowGrid = new Grid();
            lotRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.46, GridUnitType.Star) });
            lotRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.54, GridUnitType.Star) });

            var lotBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, lineThickness, 0),
                Padding = new Thickness(3, 2, 3, 2)
            };
            // Lot #: label on top, the serial below scaled down to fit the cell:
            // product 3 lines (B261130 / .E1.27C / .001), Sub Assy 4 lines (261210 / .SG1 / .23002 / .0001) and a bigger size cap.
            var lotStack = new Grid();
            lotStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            lotStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            lotStack.Children.Add(new TextBlock { Text = "Lot #", FontSize = 10, FontWeight = FontWeights.Bold });
            var lotValue = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
                Child = new TextBlock
                {
                    Text = boxSerial.Length > 0 ? FormatLot(boxSerial, subAssy) : "-",
                    FontSize = subAssy ? 18 : 14,   // upper limit: the Viewbox only scales it down to the cell (DownOnly)
                    FontWeight = FontWeights.Bold,
                    TextWrapping = TextWrapping.NoWrap
                }
            };
            Grid.SetRow(lotValue, 1);
            lotStack.Children.Add(lotValue);
            lotBorder.Child = lotStack;
            Grid.SetColumn(lotBorder, 0);
            lotRowGrid.Children.Add(lotBorder);

            // Right cell = space for the stamp. A Spare Part / Trial box gets a small header at the same height as "Lot #",
            // with a divider under it ("SP", "Trial" or "SP / Trial"); the rest stays blank for the stamp.
            var spareCell = new Border();
            string mark = sparePart && trial ? "SP / Trial" : sparePart ? "SP" : trial ? "Trial" : "";
            if (mark.Length > 0)
            {
                var stampGrid = new Grid();
                stampGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                stampGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                stampGrid.Children.Add(new Border
                {
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, 0, lineThickness),
                    Padding = new Thickness(3, 2, 3, 1),   // same top padding as the Lot # cell, so the texts line up
                    Child = new TextBlock
                    {
                        Text = mark,
                        FontSize = 11,
                        FontWeight = FontWeights.ExtraBold,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                });
                spareCell.Child = stampGrid;
            }
            Grid.SetColumn(spareCell, 1);
            lotRowGrid.Children.Add(spareCell);

            Grid.SetRow(lotRowGrid, 1);
            col2Grid.Children.Add(lotRowGrid);

            Grid.SetColumn(col2Grid, 2);
            row2.Children.Add(col2Grid);

            Grid.SetRow(row2, 2);
            grid.Children.Add(row2);

            // ── Row 3: Footer – PT. SUNGWOO INDONESIA | Checker name ─────────────
            var footerBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, lineThickness, 0, 0)
            };
            var footerGrid = new Grid();
            // Align the divider with the Lot # / Blank divider in Row 2:
            // 0.28 + 0.32 + (0.40 * 0.46) = 0.784* left, 0.40 * 0.54 = 0.216* right.
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.784, GridUnitType.Star) });
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.216, GridUnitType.Star) });

            var mfgBorder = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, lineThickness, 0),
                Padding = new Thickness(6, 2, 6, 2)
            };
            mfgBorder.Child = new TextBlock
            {
                Text = SchedulerDb.CompanyName,   // "Company=" in db.ini
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(mfgBorder, 0);
            footerGrid.Children.Add(mfgBorder);

            var checkerBorder = new Border
            {
                Padding = new Thickness(6, 2, 6, 2)
            };
            // Checker typed in Pengaturan; shrinks to fit when the name is long.
            checkerBorder.Child = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                Child = new TextBlock
                {
                    Text = (checkerName ?? "").Trim(),
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(checkerBorder, 1);
            footerGrid.Children.Add(checkerBorder);

            footerBorder.Child = footerGrid;
            Grid.SetRow(footerBorder, 3);
            grid.Children.Add(footerBorder);

            frame.Child = grid;
            root.Child = frame;

            root.Measure(new Size(LabelWidth, height));
            root.Arrange(new Rect(0, 0, LabelWidth, height));
            root.UpdateLayout();

            return root;
        }

        /// <summary>Centred bold lines that wrap at <paramref name="width"/> and shrink together when too high for the cell.</summary>
        private static Viewbox FitText(double width, params (string Text, double Size)[] lines)
        {
            var stack = new StackPanel { Width = width };
            foreach (var (text, size) in lines)
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                stack.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = size,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.Black,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            return new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = stack };
        }

        private static readonly QRCodeGenerator _qrGenerator = new QRCodeGenerator();

        /// <summary>
        /// QR code generated as an exact 1-bit/grayscale bitmap displayed with NearestNeighbor scaling,
        /// ensuring every module is a razor-sharp square with zero anti-aliasing blur.
        /// </summary>
        private static FrameworkElement MakeQrBitmap(string text, double margin, QRCodeGenerator.ECCLevel level = QRCodeGenerator.ECCLevel.M,
            int quietModules = 0)
        {
            var data = _qrGenerator.CreateQrCode(text, level);
            var m = data.ModuleMatrix;
            int total = m.Count;

            int minX = total, minY = total, maxX = -1, maxY = -1;
            for (int y = 0; y < total; y++)
                for (int x = 0; x < total; x++)
                    if (m[y][x])
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }

            if (maxX < 0) return new Border();

            // quietModules = white modules around the code (blank margin), so a smudge on a border line does not touch it
            int code = Math.Max(maxX - minX + 1, maxY - minY + 1);
            int size = code + 2 * quietModules;
            var raw = new byte[size * size];
            for (int y = 0; y < size; y++)
            {
                int srcY = y - quietModules + minY;
                for (int x = 0; x < size; x++)
                {
                    int srcX = x - quietModules + minX;
                    bool dark = srcY >= minY && srcX >= minX && srcY < total && srcX < total
                                && y >= quietModules && x >= quietModules && y < quietModules + code && x < quietModules + code
                                && m[srcY][srcX];
                    raw[y * size + x] = dark ? (byte)0 : (byte)255;
                }
            }

            var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, raw, size);
            bitmap.Freeze();

            var img = new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(margin),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            RenderOptions.SetEdgeMode(img, EdgeMode.Aliased);
            return img;
        }

        /// <summary>
        /// The driver's roll paper with the page length set to 55 mm. A driver that refuses (or would change the width)
        /// keeps its own paper setting.
        /// </summary>
        private static PrintTicket? PrepareRollTicket(PrintQueue queue)
        {
            PrintTicket? current = SafeTicket(() => queue.UserPrintTicket ?? queue.DefaultPrintTicket);
            if (current?.PageMediaSize?.Width is not double width) return current;
            try
            {
                PrintTicket wanted = current.Clone();
                wanted.PageMediaSize = new PageMediaSize(width, RollLength);
                PrintTicket validated = queue.MergeAndValidatePrintTicket(current, wanted).ValidatedPrintTicket;
                return validated.PageMediaSize?.Width is double got && IsRollWidth(got * 25.4 / 96.0) ? validated : current;
            }
            catch (Exception ex)
            {
                AppLog.Error("BoxLabelPrinter.PrepareRollTicket", ex);
                return current;
            }
        }

        private static PrintTicket? PrepareTicket(PrintQueue queue, Size expected, out Size pageSize, out bool sizeChanged)
        {
            pageSize = expected;
            sizeChanged = false;
            try
            {
                PrintTicket current = queue.UserPrintTicket ?? queue.DefaultPrintTicket;
                PrintTicket wanted = current.Clone();
                wanted.PageMediaSize = new PageMediaSize(expected.Width, expected.Height);

                PrintTicket validated = queue.MergeAndValidatePrintTicket(current, wanted).ValidatedPrintTicket;

                PageMediaSize? got = validated.PageMediaSize;
                if (got != null && got.Width.HasValue && got.Height.HasValue)
                {
                    pageSize = new Size(got.Width.Value, got.Height.Value);
                    double tolerance = 4.0 * CmToPx / 10.0; // 4 mm, same as HasLabelPaper (inch-rounded sizes such as 2.4 x 3.5 in)
                    sizeChanged = Math.Abs(pageSize.Width - expected.Width) > tolerance ||
                                  Math.Abs(pageSize.Height - expected.Height) > tolerance;
                }
                return validated;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Full name of the printer used by the last Print() call (null when no printer was found). Saved in box_print_job.printer.</summary>
        public static string? LastPrinterName { get; private set; }

        /// <summary>The printer chosen in Pengaturan, or the Windows default when none is chosen. Null when not found.</summary>
        private static PrintQueue? GetLabelPrintQueue() => FindQueue(AppSettings.Current.PrinterName);

        /// <summary>Printer by name; empty name = Windows default printer.</summary>
        private static PrintQueue? FindQueue(string? name)
        {
            try
            {
                var server = new LocalPrintServer();
                if (string.IsNullOrWhiteSpace(name)) return server.DefaultPrintQueue;
                foreach (PrintQueue q in server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections }))
                    if (string.Equals(q.FullName, name, StringComparison.OrdinalIgnoreCase)) return q;
                return null;   // chosen printer removed / renamed: do NOT silently print on another printer
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Installed printers (local + network connections), for the Pengaturan window.</summary>
        public static System.Collections.Generic.List<string> ListPrinters()
        {
            var list = new System.Collections.Generic.List<string>();
            try
            {
                var server = new LocalPrintServer();
                foreach (PrintQueue q in server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections }))
                    list.Add(q.FullName);
            }
            catch { /* spooler not running: empty list */ }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        /// <summary>
        /// True when the printer's paper in its driver settings (Printer Preferences) is 90 × 60 mm, either way round.
        /// Used to find the label printer by itself, so it does not have to be the Windows default printer.
        /// Works whatever the Windows region / measurement system is (metric or US/imperial): it checks the
        /// user and default print tickets, the raw PrintTicket XML (custom-size parameters in microns) and the
        /// paper name ("60x90mm", "2.36 x 3.54 in", "2.4\" x 3.5\"", "90*60", ...).
        /// </summary>
        public static bool HasLabelPaper(string name)
        {
            var q = FindQueue(name);
            if (q == null) return false;
            try
            {
                foreach (var t in new[] { SafeTicket(() => q.UserPrintTicket), SafeTicket(() => q.DefaultPrintTicket) })
                {
                    if (t == null) continue;
                    foreach (var (wMm, hMm) in PaperSizesMm(t))
                        if (IsLabelSize(wMm, hMm)) return true;
                }
            }
            catch { /* driver error: not a label printer */ }
            return false;
        }

        private static PrintTicket? SafeTicket(Func<PrintTicket?> get)
        {
            try { return get(); } catch { return null; }
        }

        /// <summary>A 75 / 80 mm thermal roll (drivers report 72 to 80 mm).</summary>
        private static bool IsRollWidth(double mm) => mm >= 70 && mm <= 82;

        /// <summary>True when the printer's driver paper is a 75 / 80 mm roll (Sub Assy labels).</summary>
        public static bool HasRollPaper(string name)
        {
            var q = FindQueue(name);
            if (q == null) return false;
            var ticket = SafeTicket(() => q.UserPrintTicket ?? q.DefaultPrintTicket);
            return ticket?.PageMediaSize?.Width is double width && IsRollWidth(width * 25.4 / 96.0);
        }

        /// <summary>90 × 60 mm either way round. Tolerance 4 mm covers inch-rounded sizes (2.4 × 3.5 in = 61 × 88.9 mm).</summary>
        internal static bool IsLabelSize(double wMm, double hMm)
        {
            bool Near(double a, double b) => Math.Abs(a - b) <= 4.0;
            return (Near(wMm, 90) && Near(hMm, 60)) || (Near(wMm, 60) && Near(hMm, 90));
        }

        /// <summary>Every paper size (mm) the ticket describes, from all the places drivers put it.</summary>
        private static System.Collections.Generic.IEnumerable<(double W, double H)> PaperSizesMm(PrintTicket t)
        {
            var list = new System.Collections.Generic.List<(double, double)>();

            // 1. Width/height as parsed by WPF (1/96 inch).
            try
            {
                PageMediaSize? s = t.PageMediaSize;
                if (s?.Width != null && s.Height != null)
                    list.Add((s.Width.Value * 25.4 / 96.0, s.Height.Value * 25.4 / 96.0));
            }
            catch { }

            // 2. Raw XML: MediaSizeWidth/Height (scored properties) and custom-size ParameterInit values, both in microns.
            string xml = "";
            try
            {
                using var ms = t.GetXmlStream();
                using var reader = new System.IO.StreamReader(ms);
                xml = reader.ReadToEnd();
            }
            catch { }
            if (xml.Length > 0)
            {
                double? w = MicronValue(xml, "MediaSizeWidth"), h = MicronValue(xml, "MediaSizeHeight");
                if (w != null && h != null) list.Add((w.Value / 1000.0, h.Value / 1000.0));
                double? cw = MicronValue(xml, "PageMediaSizeMediaSizeWidth"), ch = MicronValue(xml, "PageMediaSizeMediaSizeHeight");
                if (cw != null && ch != null) list.Add((cw.Value / 1000.0, ch.Value / 1000.0));

                // Paper name in the XML (e.g. ns0000:User0000000257 with DisplayName "60x90mm" or "2.36x3.54in").
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                             xml, "(?:name|DisplayName)=\"([^\"]+)\"|<psf:Value[^>]*>([^<]+)</psf:Value>"))
                    if (ParseSizeName(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) is { } sz) list.Add(sz);
            }

            // 3. Paper name as WPF reports it.
            try
            {
                if (ParseSizeName(t.PageMediaSize?.PageMediaSizeName?.ToString()) is { } sz) list.Add(sz);
            }
            catch { }

            return list;
        }

        /// <summary>First numeric value following the given property / parameter name in PrintTicket XML (microns).</summary>
        private static double? MicronValue(string xml, string key)
        {
            var m = System.Text.RegularExpressions.Regex.Match(xml,
                ":" + key + "\"[\\s\\S]{0,300}?<psf:Value[^>]*>\\s*([0-9]+(?:\\.[0-9]+)?)\\s*</psf:Value>");
            return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0
                ? v : null;
        }

        /// <summary>
        /// "60x90mm", "90 X 60 mm", "2.36x3.54in", "2.4\" x 3.5\"", "6 x 9 cm", "60*90", "2,36 x 3,54 inch" → size in mm.
        /// No unit: numbers ≤ 10 are taken as inches, larger as mm.
        /// </summary>
        internal static (double W, double H)? ParseSizeName(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(text,
                "([0-9]+(?:[.,][0-9]+)?)\\s*(mm|cm|in|inch|\"|'')?\\s*[xX×*]\\s*([0-9]+(?:[.,][0-9]+)?)\\s*(mm|cm|inches|inch|in|\"|'')?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            static double Num(string s) => double.Parse(s.Replace(',', '.'), CultureInfo.InvariantCulture);
            double a = Num(m.Groups[1].Value), b = Num(m.Groups[3].Value);
            string unit = (m.Groups[4].Success && m.Groups[4].Value.Length > 0 ? m.Groups[4].Value : m.Groups[2].Value).ToLowerInvariant();
            double f = unit switch
            {
                "mm" => 1.0,
                "cm" => 10.0,
                "in" or "inch" or "inches" or "\"" or "''" => 25.4,
                _ => Math.Max(a, b) <= 10 ? 25.4 : 1.0
            };
            return (a * f, b * f);
        }

        /// <summary>Installed printers whose paper is 90 × 60 mm (see <see cref="HasLabelPaper"/>).</summary>
        public static System.Collections.Generic.List<string> FindLabelPrinters() =>
            ListPrinters().FindAll(HasLabelPaper);

        /// <summary>Name of the Windows default printer, or "" when there is none.</summary>
        public static string DefaultPrinterName()
        {
            try { return new LocalPrintServer().DefaultPrintQueue?.FullName ?? ""; }
            catch { return ""; }
        }

        /// <summary>Short status of a printer for the Pengaturan window ("Siap", "Offline", ...). Empty name = Windows default.</summary>
        public static string PrinterStatus(string? name)
        {
            var q = FindQueue(name);
            if (q == null) return "Printer tidak ditemukan";
            try
            {
                q.Refresh();
                if (q.IsOffline || q.IsNotAvailable) return "Offline";
                if (q.IsPaused) return "Dijeda (paused)";
                if (q.IsOutOfPaper) return "Kertas habis";
                if (q.IsPaperJammed) return "Kertas macet";
                if (q.IsDoorOpened) return "Tutup printer terbuka";
                if (q.IsInError || q.NeedUserIntervention) return "Error";
                return "Siap";
            }
            catch
            {
                return "Status tidak diketahui";
            }
        }

        /// <summary>Product box: B261130.E1.27C.001 → "B261130\n.E1.27C\n.001" (date / line code + barcode / box number).
        /// Sub Assy box: 261210.SG1.23002.0001 → "261210\n.SG1\n.23002\n.0001" (one line per part, so the text can be bigger).
        /// A serial with fewer than 3 parts is printed as it is.</summary>
        internal static string FormatLot(string boxSerial, bool subAssy)
        {
            string[] parts = boxSerial.Split('.');
            if (parts.Length < 3) return boxSerial;
            if (subAssy) return string.Join("\n.", parts);
            return parts[0] + "\n." + string.Join(".", parts, 1, parts.Length - 2) + "\n." + parts[^1];
        }
    }
}
