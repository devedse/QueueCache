// SPDX-License-Identifier: MIT
#pragma once
// Stabilization R12: the build variant, independent of Debug/Release. The MSBuild property QueueCacheVariant (Lab
// by default; build/Build.ps1 -Variant) defines QCACHE_LAB_CONTROLS for both drivers and writes the variant into
// their version resource (Comments: "QueueCache variant Lab" or "QueueCache variant Distribution").
//   1, Lab: every test control: fault injection, artificial delays and gates, the RAM disk's allocation-failure
//      simulation and the behaviour-changing DiagnosticMode overrides. The VM, the lab package and its installer.
//   0, Distribution: those controls are compiled out. Their control numbers stay reserved and are refused with
//      STATUS_NOT_SUPPORTED before anything is read or changed. The unsigned attestation CAB is built from it.
// A translation unit without the definition does not compile, so no build silently picks a variant.
#if !defined(QCACHE_LAB_CONTROLS) || (QCACHE_LAB_CONTROLS != 0 && QCACHE_LAB_CONTROLS != 1)
#error QCACHE_LAB_CONTROLS must be 1 (QueueCacheVariant=Lab) or 0 (QueueCacheVariant=Distribution).
#elif QCACHE_LAB_CONTROLS
#pragma detect_mismatch("QCACHE_LAB_CONTROLS", "1")
#else
#pragma detect_mismatch("QCACHE_LAB_CONTROLS", "0")
#endif
