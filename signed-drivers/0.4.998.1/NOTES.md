# 0.4.998.1

- **Submitted:** `QueueCache-0.4.998.1-x64-attestation-unsigned.cab` from release `0.4.998.1-beta` (master
  `a0fbcfe`), SHA-256 `925754FC8EB27F8EA7B051C58173B9116DF642C33CE557E635C97A0401B99CC4`.
- **Returned:** `Signed_1152921505702812518.zip` from Partner Center attestation signing on 2026-12-23, SHA-256
  `A4227E74D9012A7915AB2F995EB747C3395DD7AC4305F966EC7CA70891EDA659`.
- **Checked before committing:** each SYS is the submitted binary with Microsoft's signature added and nothing else
  changed (`Assert-ReturnedDrivers`, `Assert-SignedImage`); both INFs are the submitted ones; both drivers are version
  0.4.998.1, Distribution. Windows accepted all eight signature checks; the signer is Microsoft Windows Hardware
  Compatibility Publisher (Microsoft Root Certificate Authority 2010).
- **Relation to the tested build:** the VM tests and `release-performance` ran on 0.4.997.1 (`3d05f0b`). `a0fbcfe` changes
  only documentation after it. The unsigned Distribution drivers of both builds have identical code and data sections; only
  the version number and the build identifiers differ.
