// SPDX-License-Identifier: MIT
#pragma once

// Each cursor is just a place to start looking in the free bitmap. It owns
// neither a chunk nor a slot. The cache mutex protects all cursors.
struct QC_SLOT_CURSOR
{
    ULONG ChunkIndex, Next;
};

// Lab only. Track a small number of interleaved sequential runs by the next
// expected disk block. On a miss, continue packing the next cursor in rotation.
// Random traffic therefore can't leave an unbounded number of open chunks.
constexpr ULONG QcPlacementWays = 4;
struct QC_PLACEMENT
{
    ULONGLONG NextBlock[QcPlacementWays];
    QC_SLOT_CURSOR Cursor[QcPlacementWays];
    ULONG Recent, Replace;
};

constexpr void QcResetPlacement(QC_PLACEMENT& p)
{
    p.Recent = p.Replace = 0;
    for (ULONG i = 0; i < QcPlacementWays; ++i)
    {
        p.NextBlock[i] = ~0ULL;
        p.Cursor[i] = {MAXULONG, 0};
    }
}

constexpr QC_SLOT_CURSOR& QcPlacementCursor(QC_PLACEMENT& p, ULONGLONG block)
{
    if (p.NextBlock[p.Recent] != block)
    {
        ULONG i = 0;
        while (i < QcPlacementWays && p.NextBlock[i] != block)
            ++i;
        if (i == QcPlacementWays)
        {
            i = p.Replace;
            p.Replace = (i + 1) % QcPlacementWays;
        }
        p.Recent = i;
    }
    p.NextBlock[p.Recent] = block + 1;
    return p.Cursor[p.Recent];
}
