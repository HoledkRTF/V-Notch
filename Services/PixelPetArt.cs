using System;
using System.Collections.Generic;

namespace VNotch.Services;

/// <summary>Pixel positions of a pet face inside the 16x16 grid.</summary>
public sealed record PixelPetFace(
    int EyeLeftX,
    int EyeRightX,
    int EyeTopY,
    int MouthX,
    int MouthY,
    int CheekRow,
    int[] CheekColumns);

/// <summary>One pet design: sprite rows, face layout, and colors.</summary>
public sealed record PixelPetDesign(
    PixelPetSpecies Species,
    string[] Rows,
    PixelPetFace Face,
    uint BodyColor,
    uint ShadeColor,
    uint AccentColor,
    bool Beak = false);

public static class PixelPetArt
{
    private static readonly PixelPetFace CatFace = new(5, 10, 7, 7, 10, 9, [3, 4, 11, 12]);
    private static readonly PixelPetFace OwlFace = new(5, 10, 7, 7, 10, 9, []);

    private static readonly PixelPetDesign Cat = new(
        PixelPetSpecies.Cat,
        [
            "................",
            "...#........#...",
            "..#b#......#b#..",
            "..#pb#....#bp#..",
            ".#bbbb#..#bbbb#.",
            ".#bbbbbbbbbbbb#.",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbsbbbbbbbbssb#",
            ".#bbbbbbbbbbbb#.",
            "..#bbbbbbbbbb#..",
            "..#bb#....#bb#..",
            "...#s#....#s#...",
            "................",
            "................"
        ],
        CatFace,
        0xFFD6A5, 0xE8A370, 0xFFE578);

    private static readonly PixelPetDesign Dragon = new(
        PixelPetSpecies.Dragon,
        [
            "................",
            "...#........#...",
            "..#y#......#y#..",
            "..#y#......#y#..",
            "..#bb#....#bb#..",
            "#ybbbbbbbbbbbby#",
            "#ybbbbbbbbbbbby#",
            "#ybbbbbbbbbbbby#",
            "#ybbbbbbbbbbbby#",
            ".#bbbbssssbbbb#.",
            "..#bbssssssbb#..",
            "..#bb#....#bb#..",
            "...#s#....#s#...",
            "................",
            "................",
            "................"
        ],
        CatFace,
        0x7BCF6B, 0xFFE08A, 0xFFB34D);

    private static readonly PixelPetDesign Fox = new(
        PixelPetSpecies.Fox,
        [
            "................",
            "..#..........#..",
            "..#b#......#b#..",
            "..#pb#....#bp#..",
            "..#bbb#..#bbb#..",
            ".#bbbbbbbbbbbb#.",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbsbbbbbbbbssb#",
            ".#sbbbbbbbbbbs#.",
            "..#bbbbbbbbbb#..",
            "..#bb#....#bb#..",
            "...#s#....#s#...",
            "................",
            "................"
        ],
        CatFace,
        0xF28C3B, 0xFFF1DC, 0xFFD166);

    private static readonly PixelPetDesign Bunny = new(
        PixelPetSpecies.Bunny,
        [
            "..#p#......#p#..",
            "..#p#......#p#..",
            "..#p#......#p#..",
            "..#b#......#b#..",
            "..#bb#....#bb#..",
            ".#bbbbbbbbbbbb#.",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            ".#bbbbbbbbbbbb#.",
            "..#bbbbbbbbbb#..",
            "..#bb#....#bb#..",
            "...#s#....#s#...",
            "................",
            "................"
        ],
        CatFace,
        0xFAF2F7, 0xD9C4D3, 0xFFD1E0);

    private static readonly PixelPetDesign Owl = new(
        PixelPetSpecies.Owl,
        [
            "................",
            "..#..........#..",
            ".#b#........#b#.",
            ".#bb#......#bb#.",
            ".#bbb#....#bbb#.",
            ".#bbbbbbbbbbbb#.",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbb#",
            "#bbsbbbbbbbbsbb#",
            ".#bbbbssssbbbb#.",
            "..#bbbbbbbbbb#..",
            "..#bb#....#bb#..",
            "...#s#....#s#...",
            "................",
            "................"
        ],
        OwlFace,
        0xC28954, 0xECCEA0, 0xFFC857,
        Beak: true);

    private static readonly IReadOnlyDictionary<PixelPetSpecies, PixelPetDesign> Designs =
        new Dictionary<PixelPetSpecies, PixelPetDesign>
        {
            [PixelPetSpecies.Cat] = Cat,
            [PixelPetSpecies.Dragon] = Dragon,
            [PixelPetSpecies.Fox] = Fox,
            [PixelPetSpecies.Bunny] = Bunny,
            [PixelPetSpecies.Owl] = Owl
        };

    public static PixelPetDesign Get(PixelPetSpecies species) =>
        Designs.TryGetValue(species, out var design) ? design : Cat;

    public static IReadOnlyCollection<PixelPetDesign> All => (IReadOnlyCollection<PixelPetDesign>)Designs.Values;
}
