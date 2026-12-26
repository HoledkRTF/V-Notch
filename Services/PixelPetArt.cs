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
    bool Beak = false,
    bool LightEyes = false);

public static class PixelPetArt
{
    // Cell roles: '#' outline, 'b' body, 's' shade/belly, 'w' wing, 'h' horn/spike, 'a' accent, 'p' pink.
    private static readonly PixelPetFace CatFace = new(6, 13, 7, 9, 10, 9, [4, 5, 14, 15]);
    private static readonly PixelPetFace DragonFace = new(14, 14, 4, 15, 8, 7, [12, 13]);
    private static readonly PixelPetFace FoxFace = new(6, 13, 8, 9, 11, 10, [5, 14]);
    private static readonly PixelPetFace BunnyFace = new(6, 13, 9, 9, 12, 11, [5, 14]);
    private static readonly PixelPetFace OwlFace = new(6, 13, 7, 9, 10, 9, []);
    private static readonly PixelPetFace PuppyFace = new(6, 13, 5, 9, 7, 6, [5, 14]);
    private static readonly PixelPetFace PandaFace = new(6, 13, 8, 9, 11, 12, [4, 5, 14, 15]);
    private static readonly PixelPetFace FrogFace = new(4, 15, 2, 9, 6, 4, [5, 14]);
    private static readonly PixelPetFace PenguinFace = new(7, 12, 4, 9, 7, 6, [7, 12]);
    private static readonly PixelPetFace UnicornFace = new(14, 14, 7, 15, 9, 10, [13, 14]);

    private static readonly PixelPetDesign Cat = new(
        PixelPetSpecies.Cat,
        [
            "....###......###....",
            "...##b##....##b##...",
            "...#bpb#....#bpb#...",
            "...#bpb#....#bpb#...",
            "..##bbb######bbb##..",
            ".##bbbbbbbbbbbbbb##.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".##bbbbbbbbbbbbbb##.",
            "..##bbbbbbbbbbbb####",
            "...##bbbbbbbbbb###b#",
            "....#bbbbbbbbbbbbbb#",
            "....#bbbbbbbbbb#####",
            "....#bbbbbbbbbb#....",
            "....##sss##sss##....",
            ".....##########.....",
            "...................."
        ],
        CatFace,
        0xFFD6A5, 0xE8A370, 0xFFE578);

    private static readonly PixelPetDesign Dragon = new(
        PixelPetSpecies.Dragon,
        [
            "...###.#h##.#h##....",
            "..##w###hh###hh##...",
            ".##www###hhh##hh##..",
            "##wwwww####hbbbbb#..",
            "#wwwwwww###bbbbbb#..",
            "wwwwwwwww##bbbbbb##.",
            "wwwwwwwww##bbbbbbb#.",
            "ww##ww##w###bbbbbb#.",
            "w###w###w###bb#bb##.",
            "##.#####bbbbsssss#..",
            "....##hbbbbbbbb###..",
            "...##hbbbbbbbbb#....",
            "####hbbbbbbbbbb#....",
            "#a##bbbbbssssss#....",
            "aaaabbbbsssssss#....",
            "#a##bbbbbsssss##....",
            "####bbbbbbbbbb#.....",
            "...##bbb###bbb#.....",
            "....#aaa#.#aaa#.....",
            "....#####.#####....."
        ],
        DragonFace,
        0x7BCF6B, 0xFFE08A, 0xFFB34D,
        WingColor: 0xF2704B,
        HornColor: 0xFFF1C9);

    private static readonly PixelPetDesign Fox = new(
        PixelPetSpecies.Fox,
        [
            "...#b##......##b#...",
            "..##bb#......#bb##..",
            "..#bbb#......#bbb#..",
            "..#bbb########bbb#..",
            ".##bbbbbbbbbbbbbb##.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".##bbbbssssssbbbb##.",
            ".###bbbssssssbbb##..",
            "##ss##bbssssbb###...",
            "sssbbbbbbbbbbb#.....",
            "#ssbbbbbssssb##.....",
            "##sbbbbbssssb#......",
            ".######ss##ss#......",
            "......########......",
            "...................."
        ],
        FoxFace,
        0xF28C3B, 0xFFF1DC, 0xFFD166);

    private static readonly PixelPetDesign Bunny = new(
        PixelPetSpecies.Bunny,
        [
            "....#bb#....#bb#....",
            "....#bp#....#pb#....",
            "....#bp#....#pb#....",
            "....#bp#....#pb#....",
            "....#bp#....#pb#....",
            "...##bb######bb##...",
            "..##bbbbbbbbbbbb##..",
            "..#bbbbbbbbbbbbbb#..",
            "..#bbbbbbbbbbbbbb#..",
            "..#bbbbbbbbbbbbbb#..",
            "..##bbbbbbbbbbbb##..",
            "...#bbbbbbbbbbbb#...",
            "...#bbbbbbbbbbbb#...",
            "...##bbbbbbbbbb##...",
            ".###bbbbbbbbbbbb#...",
            ".#ssbbbbbbbbbbbb#...",
            ".#ssbbbbbbbbbbbb#...",
            ".###ssss####ssss#...",
            "...######..######...",
            "...................."
        ],
        BunnyFace,
        0xFAF2F7, 0xD9C4D3, 0xFFD1E0);

    private static readonly PixelPetDesign Owl = new(
        PixelPetSpecies.Owl,
        [
            "...###........###...",
            "...#b##......##b#...",
            "..##bb########bb##..",
            ".##bbbbbbbbbbbbbb##.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbssssssssssssbb#.",
            ".#bbssssssssssssbb#.",
            ".#bbssssssssssssbb#.",
            ".#bbssssssssssssbb#.",
            ".#wwssssssssssssww#.",
            ".#wwssssssssssssww#.",
            ".#wwssssssssssssww#.",
            ".#wwssssssssssssww#.",
            ".#wwssssssssssssww#.",
            ".#wwbbssssssssbbww#.",
            ".##wwbbssssssbbww##.",
            "..##wbbbbbbbbbbw##..",
            "...##aa######aa##...",
            "....####....####....",
            "...................."
        ],
        OwlFace,
        0xC28954, 0xECCEA0, 0xFFC857,
        WingColor: 0x8C5B34,
        Beak: true);

    private static readonly PixelPetDesign Puppy = new(
        PixelPetSpecies.Puppy,
        [
            "...##############...",
            ".###bbbbbbbbbbbb###.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bb#bbbbbbbbbb#bb#.",
            ".#bb#bbbbbbbbbb#bb#.",
            ".#bb#bbbbbbbbbb#bb#.",
            ".#bb#bbbbbbbbbb#bb#.",
            ".#bb#bbbbbbbbbb#bb#.",
            ".#bb#bbbbbpbbbb#bb#.",
            ".#bb#bbbbbbbbbb#bb#.",
            ".##bbbbbbbbbbbbbb##.",
            "..#aaaaaaaaaaaaaa#..",
            "..##bbbbbbbbbbbb###.",
            "...#bbbbbbbbbbbbbb#.",
            "...#bbbbbbbbbbbb###.",
            "...#bbssssssssbb#...",
            "...#bbbbbbbbbbbb#...",
            "...##sss####sss##...",
            "....#####..#####....",
            "....................",
        ],
        PuppyFace,
        0xE0A458, 0xFFF0D0, 0xE0524E);

    private static readonly PixelPetDesign Panda = new(
        PixelPetSpecies.Panda,
        [
            "...#####....#####...",
            "..##sss##..##sss##..",
            "..#sssss#..#sssss#..",
            ".##sssss####sssss##.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbsssbbbbsssbbb#.",
            ".#bbbsssbbbbsssbbb#.",
            ".#bbbsssbbbbsssbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".#bbbbbbbbbbbbbbbb#.",
            ".##bbbbbbbbbbbbbb##.",
            ".###bbbbbbbbbbbb###.",
            ".#ssssbbbbbbbbssss#.",
            ".#ssssbbbbbbbbssss#.",
            ".#ssssbbbbbbbbssss#.",
            ".###ssss####ssss###.",
            "..#sssss#..#sssss#..",
            "..#######..#######.."
        ],
        PandaFace,
        0xF2EFE8, 0x2E2A33, 0x7FBF5A,
        LightEyes: true);

    private static readonly PixelPetDesign Frog = new(
        PixelPetSpecies.Frog,
        [
            "..#####......#####..",
            ".##bbb##....##bbb##.",
            ".#bbbbb#....#bbbbb#.",
            ".#bbbbb######bbbbb#.",
            "##bbbbbbbbbbbbbbbb##",
            "#bbbbbbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbbbbbb#",
            "#bbbbbbbbbbbbbbbbbb#",
            "#bbbssssssssssssbbb#",
            "#bbbssssssssssssbbb#",
            "#bbbbssssssssssbbbb#",
            "##bbbbssssssssbbbb##",
            "##bbbbbbbbbbbbbbbb##",
            "#bbb##bbbbbbbb##bbb#",
            "#bbb##bbbbbbbb##bbb#",
            "#ssss##########ssss#",
            "######........######",
            "....................",
            "...................."
        ],
        FrogFace,
        0x7CC96B, 0xDDF2A6, 0xFF8A80);

    private static readonly PixelPetDesign Penguin = new(
        PixelPetSpecies.Penguin,
        [
            ".......######.......",
            "......#bbbbbb#......",
            ".....#bbbbbbbb#.....",
            ".....#bbbbbbbb#.....",
            ".....#bssssssb#.....",
            ".....#bssssssb#.....",
            ".....#bssssssb#.....",
            ".....#bssssssb#.....",
            "....#bwsssssswb#....",
            "....#bwsssssswb#....",
            "....#bwsssssswb#....",
            "....#bwsssssswb#....",
            "....#bbssssssbb#....",
            ".....#bbssssbb#.....",
            ".....#bbbbbbbb#.....",
            ".....##########.....",
            "....#aa#....#aa#....",
            "....####....####....",
            "....................",
            "...................."
        ],
        PenguinFace,
        0x2F364D, 0xF3F6FB, 0xF5A623,
        WingColor: 0x22273A);

    private static readonly PixelPetDesign Unicorn = new(
        PixelPetSpecies.Unicorn,
        [
            "...............##h#.",
            "..............##hh#.",
            "..........#####hh##.",
            ".........##wbb#h##..",
            ".........#wbbbbb##..",
            "........##wbbbbbb##.",
            "........#wwbbbbbbb#.",
            ".......##wwbbbbbbb#.",
            ".......#wwwbbbbbbb#.",
            ".......##ww#bbbbbb#.",
            "##########wwbbbbb##.",
            "#wwwwbbbbbbbbbb###..",
            "www#bbbbbbbbbbb#....",
            "####bbssssssssb#....",
            "...#bbbsssssssb#....",
            "...##bb#####bb##....",
            "....#aa#...#aa#.....",
            "....####...####.....",
            "....................",
            "...................."
        ],
        UnicornFace,
        0xF7F2FF, 0xE0D0F5, 0xC7A3FF,
        WingColor: 0xFF9ED2,
        HornColor: 0xFFE27A);

    private static readonly IReadOnlyDictionary<PixelPetSpecies, PixelPetDesign> Designs =
        new Dictionary<PixelPetSpecies, PixelPetDesign>
        {
            [PixelPetSpecies.Cat] = Cat,
            [PixelPetSpecies.Dragon] = Dragon,
            [PixelPetSpecies.Fox] = Fox,
            [PixelPetSpecies.Bunny] = Bunny,
            [PixelPetSpecies.Owl] = Owl,
            [PixelPetSpecies.Puppy] = Puppy,
            [PixelPetSpecies.Panda] = Panda,
            [PixelPetSpecies.Frog] = Frog,
            [PixelPetSpecies.Penguin] = Penguin,
            [PixelPetSpecies.Unicorn] = Unicorn
        };

    public static PixelPetDesign Get(PixelPetSpecies species) =>
        Designs.TryGetValue(species, out var design) ? design : Cat;

    public static IReadOnlyCollection<PixelPetDesign> All => (IReadOnlyCollection<PixelPetDesign>)Designs.Values;
}
