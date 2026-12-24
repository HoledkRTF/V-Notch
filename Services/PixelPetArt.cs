using System;
using System.Collections.Generic;

namespace VNotch.Services;

/// <summary>Pixel positions of a pet face inside the 20x20 grid.</summary>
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
    uint WingColor = 0,
    uint HornColor = 0,
    bool Beak = false);

public static class PixelPetArt
{
    // Cell roles: '#' outline, 'b' body, 's' shade/belly, 'w' wing, 'h' horn/spike, 'a' accent, 'p' pink.
    private static readonly PixelPetFace CatFace = new(6, 13, 8, 9, 11, 10, [4, 5, 14, 15]);
    private static readonly PixelPetFace DragonFace = new(11, 14, 4, 15, 6, 5, [10, 17]);
    private static readonly PixelPetFace FoxFace = new(6, 13, 8, 9, 11, 10, [5, 14]);
    private static readonly PixelPetFace BunnyFace = new(6, 13, 9, 9, 12, 11, [5, 14]);
    private static readonly PixelPetFace OwlFace = new(6, 13, 7, 9, 10, 9, []);

    private static readonly PixelPetDesign Cat = new(
        PixelPetSpecies.Cat,
        [
            "....................",
            ".....#........#.....",
            "....#b#......#b#....",
            "....#pb#....#bp#....",
            "....#bb#....#bb#....",
            "...#bbb#....#bbb#...",
            "..#bbbbbbbbbbbbbb#..",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            "..#bbbbbbbbbbbbbb#..",
            "..#bbb#......#bbb#..",
            "..#sss#......#sss#..",
            "..#####......#####..",
            "....................",
            "...................."
        ],
        CatFace,
        0xFFD6A5, 0xE8A370, 0xFFE578);

    private static readonly PixelPetDesign Dragon = new(
        PixelPetSpecies.Dragon,
        [
            ".........#h##h#.....",
            "........#hh##hh#....",
            ".#www#..#bbbbbb#....",
            "#wwwaww#.#bbbbbbbb#.",
            "#wwawww#.#bbbbbbbb#.",
            "#wwawww#.#bbbbbbbba#",
            "#wwwaww#.#bbbbbbbbb#",
            ".#wwaww#.#bbbbbbbb#.",
            "..#wwa#.#bbbbbbbb#..",
            "..#wwa#bbbbbbbbbb#..",
            "...#h##bbbbbbbbbbb#.",
            "..#h##bbbbbbbbbbbb#.",
            "..#h##bbssssssssbb#.",
            ".#h##bbsssssssbb#...",
            "#hb##bsssssssssb#...",
            ".#bb##bsssssssb#....",
            ".###############....",
            "......#s#..#s#......",
            "......###..###......",
            "...................."
        ],
        DragonFace,
        0x7BCF6B, 0xFFE08A, 0xFFB34D,
        WingColor: 0xF2704B,
        HornColor: 0xFFF1C9);

    private static readonly PixelPetDesign Fox = new(
        PixelPetSpecies.Fox,
        [
            ".....#........#.....",
            "....#a#......#a#....",
            "...#bb#......#bb#...",
            "...#bb#......#bb#...",
            "..#bbbb#....#bbbb#..",
            "..#bbbbb#..#bbbbb#..",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbsbbbbbbbbbbssb#.",
            ".#bbssssssssssssbb#.",
            ".#bbssssssssssssbb#.",
            ".#bbbssssssssssbbb#.",
            "..#bbssssssssssbb#..",
            "..#bssssssssssssb#..",
            "..#bbb#......#bbb#..",
            "..#sss#......#sss#..",
            "..#####......#####..",
            "....................",
            "...................."
        ],
        FoxFace,
        0xF28C3B, 0xFFF1DC, 0xFFD166);

    private static readonly PixelPetDesign Bunny = new(
        PixelPetSpecies.Bunny,
        [
            "....###......###....",
            "....#p#......#p#....",
            "....#p#......#p#....",
            "....#p#......#p#....",
            "....#p#......#p#....",
            "....#b#......#b#....",
            "...#bbb#....#bbb#...",
            "..#bbbbbbbbbbbbbb#..",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            "..#bbbbbbbbbbbbbb#..",
            "..#bbbbbbbbbbbbbb#..",
            "..#bbb#......#bbb#..",
            "..#bbb#......#bbb#..",
            "..#sss#......#sss#..",
            "..#####......#####..",
            "....................",
            "...................."
        ],
        BunnyFace,
        0xFAF2F7, 0xD9C4D3, 0xFFD1E0);

    private static readonly PixelPetDesign Owl = new(
        PixelPetSpecies.Owl,
        [
            "....##........##....",
            "...#bb#......#bb#...",
            "..#bbb#......#bbb#..",
            "..#bbbb#....#bbbb#..",
            ".#bbbbbb#..#bbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            "#bbbbbbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbbbbbb#",
            "#bwbbbbbbbbbbbbbbwb#",
            "#bwbbbbbbbbbbbbbbwb#",
            ".#wwssssssssssssww#.",
            ".#bwsssssssssssswb#.",
            "..#bssssssssssssb#..",
            "..#ssssssssssssss#..",
            "..#ssssssssssssss#..",
            "..#aaa#......#aaa#..",
            "..#####......#####..",
            "....................",
            "...................."
        ],
        OwlFace,
        0xC28954, 0xECCEA0, 0xFFC857,
        WingColor: 0xA9744A,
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
