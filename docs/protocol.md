# Release protocol v1

A version number is a label. A file identity is a SHA-256 digest of its bytes. A release decision also needs a specific destination, operator, window, starting state and evidence. All JSON records use UTF-8 and lower camel case fields. The reader rejects duplicate and unexpected fields in typed records. Digest strings are uppercase hexadecimal. Source revisions are full lowercase Git object IDs.

## Read-only local review

An operator can supply a private profile to `inspect`. The example below illustrates its shape. The two placeholders must come from independent, trusted records. Keep the profile outside the checkout. Relative paths resolve from the profile folder.

```json
{
  "candidate": "candidate.json",
  "baseline": "previous-stable.json",
  "artifacts": {
    "installer": "installer.bin",
    "executable": "extracted-desktop.bin",
    "backend": "service.zip"
  },
  "publisherSha256": "<trusted publisher certificate SHA-256>",
  "reviewedManifestSha256": "<independently reviewed service manifest SHA-256>"
}
```

Use retained local files only. Never open an unsolicited profile. This is a local operator input with filesystem paths, excluded from the machine-to-machine handoff. The checker verifies the exact [Companion signed envelope](https://github.com/Echo-Scorpion/pcmrp-companion/blob/main/scripts/release/companion/ReleaseManifest.ps1), version progression, installer size, desktop executable, ZIP and every listed member of the independently selected service manifest. It never extracts or executes the files. It uses a pinned certificate and SHA-256 CMS signature, checks validity dates and does not establish system certificate trust. Verify the actual Windows publisher, enrollment, authenticated service and private operational evidence separately.

## Handoff folder

The proposed inbox has fixed leaf names. No scripts, execution arguments, caller-controlled paths or trust settings belong in an inbox. The receiving operator supplies a separate trusted profile with `publisherSha256`, `operatorSha256` and `destination`. Publisher and operator have distinct certificates.

| File | Meaning |
| --- | --- |
| baseline.json | Verified previous signed stable envelope |
| candidate.json | Frozen signed candidate envelope |
| installer.bin, desktop.bin, service.zip | The three artifacts bound by the candidate |
| evidence.json | Evidence index binding the client pair, route, reviewed manifest, revisions and receipt fingerprints |
| approval.p7m | Attached CMS approval over the exact approval JSON, written last |
| stable.json | Practice fixture only, compared against the candidate before publishing to the disposable target |

The authorization record contains the scope, operation ID, destination, recovery owner, SHA-256 of the baseline, candidate and evidence records, UTC approval and expiration times and minutes reserved for recovery and observation. The time window must be current and fit within 24 hours. The exact record types and required proof names are in [Approval.cs](../src/Protocol/Approval.cs).

The practice scope is `companion-practice-v1`. Fixtures use ephemeral test identities. Only the generated isolated practice folder accepts mutations. The distinct `companion-connected-v1` scope supports read-only preflight. An evidence index binds references and does not independently prove that Windows acceptance happened. Operational review still needs the actual supporting records, an authenticated operator, current target state and revocation checks. Neither mode authorizes production changes.

## Compare a retained service

The optional `previousService` object in the private review profile contains `archive` (a path to the prior service ZIP) and `reviewedManifestSha256` (its independently reviewed manifest hash). Both records must verify under the selected publisher. The inspector validates the archives and every file without extraction. It reports retained, added, replaced and removed file counts and compares the build and runtime lock hashes. A missing or changed lock requires review. Matching locks alone do not establish a supported upgrade. Without this object, the comparison is unavailable.

## Compatibility

Both projects ship a copy of the same protocol source for standalone builds. Before accepting a change, compare the protocol files and cross-test an exercise created by the release console with the VM command line. If the shape changes, introduce a new scope version. Keep old and new desktop checks separate. A signed stable record may differ by channel only in its payload and must preserve all selected artifact fingerprints and installer size.

## Current limits

Practice assumes the operator has exclusive control of a fresh local folder. The fixture marker and receipt journal are local files and have no independent authority. Never place these folders in a public checkout or a location writable by unrelated users. The worker never requests an administrator token. Real service activation, database procedures, signing, automatic installation and publication require a separately reviewed site integration.
