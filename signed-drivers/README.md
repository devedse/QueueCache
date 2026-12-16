# Microsoft-signed drivers

Each folder here holds one set of QueueCache drivers that Microsoft signed (attestation signing in Partner
Center). The newest set is what a Stable release ships. CI never signs anything itself.

```
signed-drivers/
  0.4.970.1/                           the drivers' version: the CI build their package came from
    Signed_1152921505702726989.zip     exactly as Partner Center returned it
```

## Adding a new set

1. **Pick the build.** Every CI build attaches its unsigned driver package to its GitHub release:
   `QueueCache-<version>-x64-attestation-unsigned.cab`, with its manifest beside it. Use a master build
   (tag `<version>-beta`) whose drivers the maintainers agreed to ship.
2. **Have it signed.** Submit that CAB in Partner Center (attestation signing, test-signing options
   unchecked) and download the signed result.
3. **Commit it.** Create `signed-drivers/<version>/` with that `<version>`, put the downloaded zip in it
   unchanged, and push to master. The push builds only the usual beta release; it never builds a Stable one.
4. **Release it.** When you want the Stable release, run the workflow by hand on master: Actions,
   "GitHubActionsBuilds", Run workflow, branch `master`, tick *signed_release*. That run builds the Stable release
   `<new version>` from master's applications and the newest set here (the drivers keep their own version) and
   **publishes it at once** as the latest release, so the updater's Stable channel offers it right away. The run
   makes no beta release.

Run it again whenever master has application changes worth releasing; it reuses the newest set until you add
another.

## What the signed build checks

`build/Build-SignedRelease.ps1` finds the newest folder and the submission it came from.
`build/Assemble-ProductionPackage.ps1` then refuses to build unless all of these hold:

- Each returned driver is the submitted binary with Microsoft's signature added, and the catalogs list exactly
  the submitted files.
- Windows accepts the signatures without test mode.
- The drivers are the Distribution variant (no test controls).
- **The driver sources are unchanged since the commit the drivers were built from.** When the drivers
  change, the signed build fails, before anything is published, with a message to sign the new build's driver
  package. A Stable release can never pair new driver code with an old signature.

## Rules

- One folder per driver version, named exactly like the version (`0.4.970.1`, no leading zeros). Only the
  zip and optional `.md` notes belong in it.
- Commit only sets the maintainers approved for release. A signed kernel driver cannot be withdrawn once it is
  published.
- To go back to the previous set, delete the newest folder and run the signed build again. That works only
  while the older set still matches the driver sources.
