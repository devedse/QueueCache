// SPDX-License-Identifier: MIT
#pragma once
#include "cacheplacement.h"

constexpr bool QcPlacementChecks()
{
    QC_PLACEMENT p = {};
    QcResetPlacement(p);
    // Interleaved groups, including block zero and the short final turn.
    // Each run must resume the cursor it left, including across 32-bit block IDs.
    for (ULONG first = 0; first < 64; first += 6)
        for (ULONG lane = 0; lane < QcPlacementWays; ++lane)
            for (ULONG i = first; i < first + 6 && i < 64; ++i)
            {
                const auto block = (static_cast<ULONGLONG>(lane) << 32) + i;
                auto& cursor = QcPlacementCursor(p, block);
                if (cursor.Next != i || cursor.ChunkIndex != (i ? lane : MAXULONG))
                    return false;
                cursor.ChunkIndex = lane;
                ++cursor.Next;
            }
    // Unrelated addresses rotate through existing cursors without losing their
    // place. Reset must discard every index before a smaller allocation.
    for (ULONG i = 0; i < 20; ++i)
        if (QcPlacementCursor(p, 1000 + 2 * i).ChunkIndex != i % QcPlacementWays)
            return false;
    QcResetPlacement(p);
    for (ULONG i = 0; i < QcPlacementWays; ++i)
        if (p.Cursor[i].ChunkIndex != MAXULONG || p.Cursor[i].Next || p.NextBlock[i] != ~0ULL)
            return false;
    return p.Recent == 0 && p.Replace == 0;
}
static_assert(QcPlacementChecks());
