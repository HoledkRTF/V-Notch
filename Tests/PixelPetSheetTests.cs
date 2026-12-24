using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VNotch.Controls;
using VNotch.Services;
using Xunit;

namespace VNotch.Tests;

[Collection("Localization")]
public sealed class PixelPetSheetTests
{
    private static readonly PixelPetSpecies[] SpeciesList =
    [
        PixelPetSpecies.Cat,
        PixelPetSpecies.Dragon,
        PixelPetSpecies.Fox,
        PixelPetSpecies.Bunny,
        PixelPetSpecies.Owl,
        PixelPetSpecies.Puppy,
        PixelPetSpecies.Panda,
        PixelPetSpecies.Frog,
        PixelPetSpecies.Penguin,
        PixelPetSpecies.Unicorn
    ];

    // Activity == null means the species' primary activity.
    private static readonly (string Label, PixelPetMood Mood, PixelPetActivity? Activity, bool Waving, bool Petting, double Time)[] Columns =
    [
        ("Idle", PixelPetMood.Idle, PixelPetActivity.None, false, false, 0.1),
        ("Playing", PixelPetMood.Playing, PixelPetActivity.None, false, false, 0.3),
        ("Nap", PixelPetMood.Nap, PixelPetActivity.None, false, false, 0.1),
        ("Happy", PixelPetMood.Happy, PixelPetActivity.None, false, false, 0.1),
        ("Sleepy", PixelPetMood.Sleepy, PixelPetActivity.None, false, false, 0.1),
        ("Wave", PixelPetMood.Idle, PixelPetActivity.None, true, false, 0.1),
        ("Pet", PixelPetMood.Idle, PixelPetActivity.None, false, true, 0.1),
        ("Act A", PixelPetMood.Idle, null, false, false, 0.2),
        ("Act B", PixelPetMood.Idle, null, false, false, 0.45),
        ("Hop A", PixelPetMood.Idle, PixelPetActivity.Hop, false, false, 0.2),
        ("Hop B", PixelPetMood.Idle, PixelPetActivity.Hop, false, false, 0.45)
    ];

    [Fact]
    public void ContactSheetRendersEverySpeciesMoodAndActivityWhenRequested() => SharedStaTestRunner.RunAsync(_ =>
    {
        string? directory = Environment.GetEnvironmentVariable("VNOTCH_PET_SHEET");
        if (string.IsNullOrWhiteSpace(directory)) return Task.CompletedTask;
        Directory.CreateDirectory(directory);

        // 1x: real size, 20 px sprites on a 32 px cell.
        DrawSheet(Path.Combine(directory, "pet-sheet-1x.png"), scale: 1, cellW: 34, cellH: 34, spriteY: 5, left: 62, top: 22, fontSize: 10);
        // 8x: nearest-neighbor enlarged sprites (160 px) on a 176 x 196 px cell.
        DrawSheet(Path.Combine(directory, "pet-sheet-8x.png"), scale: 8, cellW: 176, cellH: 196, spriteY: 24, left: 90, top: 32, fontSize: 14);
        Assert.True(File.Exists(Path.Combine(directory, "pet-sheet-1x.png")));
        Assert.True(File.Exists(Path.Combine(directory, "pet-sheet-8x.png")));
        return Task.CompletedTask;
    });

    private static void DrawSheet(string path, double scale, int cellW, int cellH, int spriteY, int left, int top, double fontSize)
    {
        double sprite = PixelPetRules.GridSize * scale;
        int width = left + Columns.Length * cellW + 6;
        int height = top + SpeciesList.Length * cellH + 6;
        var visual = new DrawingVisual();
        RenderOptions.SetEdgeMode(visual, EdgeMode.Aliased);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(24, 33, 44)), null, new Rect(0, 0, width, height));
            var typeface = new Typeface("Segoe UI");
            var labelBrush = new SolidColorBrush(Color.FromRgb(215, 226, 238));
            for (int c = 0; c < Columns.Length; c++)
            {
                var text = MakeText(Columns[c].Label, fontSize, labelBrush, typeface);
                double x = left + c * cellW + (cellW - text.Width) / 2;
                double y = Math.Max(0, (top - text.Height) / 2);
                dc.DrawText(text, new Point(Math.Max(0, x), y));
            }
            for (int r = 0; r < SpeciesList.Length; r++)
            {
                var species = SpeciesList[r];
                var rowText = MakeText(species.ToString(), fontSize, labelBrush, typeface);
                double labelX = Math.Max(2, (left - rowText.Width) / 2);
                double labelY = top + r * cellH + spriteY + (sprite - rowText.Height) / 2;
                dc.DrawText(rowText, new Point(labelX, labelY));
                for (int c = 0; c < Columns.Length; c++)
                {
                    var column = Columns[c];
                    PixelPetActivity activity = column.Activity
                        ?? PixelPetRules.SelectActivity(species, PixelPetMood.Idle, 0.1, reduceMotion: false);
                    double x = left + c * cellW + (cellW - sprite) / 2;
                    double y = top + r * cellH + spriteY;
                    dc.PushTransform(new TranslateTransform(x, y));
                    dc.PushTransform(new ScaleTransform(scale, scale));
                    PixelPet.RenderPreview(dc, species, PixelPetRules.GridSize, PixelPetRules.GridSize, column.Time,
                        reduceMotion: false, column.Mood, activity, waving: column.Waving, petting: column.Petting);
                    dc.Pop();
                    dc.Pop();
                }
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static FormattedText MakeText(string text, double size, Brush brush, Typeface typeface) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush, 1.0);
}
