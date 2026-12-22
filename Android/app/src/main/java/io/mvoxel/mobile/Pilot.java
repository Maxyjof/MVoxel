package io.mvoxel.mobile;

/** The mobile pilot faces +Z. IDs and bind pivots form part of the saved project format. */
final class Pilot {
    private static final int INK = 0x12243B, BLUE = 0x285686, SILVER = 0x6998AF,
        WHITE = 0xF6F2DE, ICE = 0xB7D7DC, RED = 0xEB502B, GOLD = 0xFFB949,
        CYAN = 0x4EEFF5, TEAL = 0x0B859F;
    private final Studio studio;
    private final boolean seed;
    private int current;

    private Pilot(Studio studio, boolean seed) {
        this.studio = studio;
        this.seed = seed;
    }

    static void build(Studio studio, boolean seed) {
        new Pilot(studio, seed).build();
    }

    private int part(String name, int parent, int x, int y, int z) {
        return current = studio.addTemplatePart(name, parent, x, y, z);
    }

    private void box(int x1, int y1, int z1, int x2, int y2, int z2, int rgb) {
        if (!seed) return;
        for (int x = Math.min(x1, x2); x <= Math.max(x1, x2); x++)
            for (int y = y1; y <= y2; y++)
                for (int z = z1; z <= z2; z++)
                    studio.seed(current, new Cell(x, y, z, 0xff000000 | rgb, 0, 0));
    }

    private void build() {
        int hips = part("骨盆", -1, 0, 13, 0);
        box(-3, 12, -2, 3, 14, 2, INK);
        box(-3, 13, -2, 3, 13, 2, SILVER);
        box(-1, 13, 3, 1, 13, 3, GOLD);
        box(0, 13, 3, 0, 13, 3, INK);
        int torso = part("躯干", hips, 0, 15, 0);
        box(-2, 15, -2, 2, 16, 2, BLUE);
        box(-2, 16, 2, 2, 16, 2, ICE);
        box(-3, 17, -2, 3, 21, 2, WHITE);
        box(-3, 17, -2, 3, 17, 2, RED);
        box(-2, 18, 3, 2, 20, 3, INK);
        box(-1, 19, 3, -1, 19, 3, CYAN);
        box(0, 19, 3, 1, 19, 3, RED);
        box(-2, 16, -4, 2, 21, -3, BLUE);
        box(-1, 17, -4, 1, 20, -4, RED);
        box(-1, 22, -1, 1, 22, 1, INK);
        int head = part("头部", torso, 0, 23, 0);
        box(-3, 23, -2, 3, 29, 2, WHITE);
        box(-4, 24, -2, 4, 28, 2, WHITE);
        box(-3, 24, -3, 3, 28, 3, ICE);
        box(-1, 29, -2, 1, 29, 2, RED);
        box(-3, 24, 3, 3, 28, 3, BLUE);
        box(-3, 25, 4, 3, 27, 4, INK);
        box(-2, 28, 3, 1, 28, 3, TEAL);
        box(-3, 28, 3, -2, 28, 3, CYAN);
        box(-1, 23, 3, 1, 23, 3, RED);
        box(-5, 28, -1, -5, 30, -1, SILVER);
        box(-5, 31, -1, -5, 31, -1, GOLD);

        for (int s = 1; s >= -1; s -= 2) {
            String side = s == 1 ? "左" : "右";
            current = head;
            box(s, 25, 4, s, 26, 4, CYAN);
            box(s * 5, 25, -1, s * 5, 27, 1, RED);
            box(s * 5, 26, 0, s * 5, 26, 0, GOLD);
            int arm = part(side + "上臂", torso, s * 5, 21, 0);
            box(s * 4, 19, -1, s * 6, 21, 1, WHITE);
            box(s * 4, 21, -1, s * 6, 22, 1, RED);
            box(s * 6, 20, -1, s * 6, 20, 1, GOLD);
            box(s * 5, 17, -1, s * 7, 18, 1, ICE);
            box(s * 6, 16, -1, s * 7, 16, 1, INK);
            int forearm = part(side + "前臂", arm, s * 7, 15, 0);
            box(s * 6, 15, -1, s * 8, 15, 1, BLUE);
            box(s * 7, 12, -1, s * 9, 14, 1, WHITE);
            box(s * 8, 13, 1, s * 8, 14, 1, TEAL);
            box(s * 8, 11, -1, s * 10, 11, 1, GOLD);
            int hand = part(side + "手", forearm, s * 9, 10, 0);
            box(s * 8, 9, -1, s * 10, 10, 1, INK);
            box(s * 9, 8, -1, s * 10, 8, 1, BLUE);
            box(s * 8, 9, 2, s * 8, 10, 2, SILVER);
            int thigh = part(side + "大腿", hips, s * 2, 11, 0);
            box(s, 7, -1, s * 3, 11, 1, WHITE);
            box(s, 10, -1, s * 3, 11, 1, BLUE);
            box(s, 7, -1, s * 3, 7, 1, RED);
            int shin = part(side + "小腿", thigh, s * 2, 6, 0);
            box(s, 2, -1, s * 3, 6, 1, ICE);
            box(s, 6, -1, s * 3, 6, 1, INK);
            box(s * 2, 3, 2, s * 2, 5, 2, WHITE);
            box(s, 2, -1, s * 3, 2, 1, GOLD);
            part(side + "脚", shin, s * 2, 1, 0);
            box(s, 0, -1, s * 3, 1, 3, BLUE);
            box(s, 0, -1, s * 3, 0, 3, INK);
            box(s, 1, 2, s * 3, 1, 3, RED);
            if (seed && s == 1) {
                studio.seedKeys(arm, 0, 73, 75, 73, 0);
                studio.seedKeys(forearm, 0, 56, 92, 56, 0);
                studio.seedKeys(hand, 0, 12, -16, 12, 0);
            }
        }
        if (seed) studio.seedKeys(head, 0, -5, 7, -5, 0);
    }
}
