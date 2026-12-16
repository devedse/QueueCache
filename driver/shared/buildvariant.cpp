// SPDX-License-Identifier: MIT
#include "buildvariant.h"

// Keep one read-only capability marker in each x64 SYS even with /OPT:REF.
// detect_mismatch in buildvariant.h prevents linking it with opposite-variant code.
#pragma section(".qcbuild", read)
#pragma comment(linker, "/include:QcBuildVariant")
extern "C" __declspec(allocate(".qcbuild")) const unsigned char QcBuildVariant[] = {'Q', 'C', 'V', QCACHE_LAB_CONTROLS};
