# Branch integration status

Status: branch content reconciliation and configured CI validation are complete. Code commit `9e6d69b6ae60f8f4519bde6652bfeaba72d11843` passed all Recovery checks and Windows/Linux release jobs. Documentation commit `7bdf5e5` also passed all Recovery checks. All 58 non-main origin branch heads are included in the refreshed [source inventory](source-inventory.md).

This is a content port onto main, not a merge of the experimental histories. Source-only claims in branch notes are not validation results.

Current user-directed workflow: integrate all remaining branch content first, using static
checks during integration. Commit/push and run the full CI validation only after the
complete content integration is ready. Do not resume per-component CI batches.
The user set a one-hour deadline at 2026-12-02 23:41:38 UTC (deadline:
2026-12-03 00:41:38 UTC). Report remaining work and validation honestly at the deadline.

## Bulk reconciliation

The remaining PAP and Cars source families and their test fixtures are now present in main's working content. Content conflicts were reconciled without merging branch history. Main retains its registered metadata identities, exception input snapshots, call captures and source AST transforms. Full-sharing arguments, native outlined calls, frame/copy recovery, receiver companions, request/environment/manager domains and source diagnostics are integrated together.

All 58 origin heads were compared by source path. The only intentionally absent historical source filenames are `SourceCleanup.cs` and `SanitizeIdentifiers.cs`: diagnostic-only analysis is implemented as `SourceReviewDiagnostics.cs`, while main's existing AST passes own identifier/source transformations. Filename coverage is not semantic validation. Historical notes and external-game tests are evidence, not claims of successful recovery.

New branch tests target .NET 10. The complete existing CI suite remains enabled with warnings treated as errors. All configured compile and behavioral regressions passed. External-image fixtures still require their stated original inputs and are not counted as executed.

## Reconciled rules and validation coverage

- Preserve exact registered metadata and physical ABI identity. A helper name, expected destination type or coincidentally matching layout cannot supply missing provenance.
- Capture values at their original native read/call. Parts, pointers and managed references must remain idempotent across rebuilding and keep later mutations observable.
- Prove the complete byte range, instruction width, ownership and exception boundary before replacing native memory operations. Whole pointer fields keep their pointee identity; partial accesses retain their exact width.
- Alias validation only removes initialization paths it independently proves. General cleanup assumptions must not enter that proof.
- Preserve main's AST source transforms. Historical text transforms remain fixture-only; unsupported recovered bodies produce explicit diagnostics.
- Compile every test project with warnings as errors. Run both the existing recovery suite and the explicit standalone manifest; aggregate failures instead of stopping after the first suite.

The CI matrix compiles 256 test projects in four shards. `tests/integrated-fixtures.json` selects 30 additional standalone suites; fixtures requiring original game binaries are compilation checks only. Synthetic emission tests bind the executing CLR's real core-library identities. Changed private reflection signatures are selected by their actual parameter counts.

Bulk integration includes PAP/Cars source families and test references, full-sharing and native-call contracts, memory/frame recovery, ARM64 vector handling, output receiver companions and source diagnostics. Integration fixes restore missing dispatcher connections and preserve stronger main behavior where old fixtures assumed narrower support. The bool/float aggregate fixtures now execute exact-bit positive cases rather than declaring supported storage unsupported.

Final validation receipts:

- Code `9e6d69b`: [Recovery 47004269466](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/47004269466), all five jobs successful. The downloaded complete log contains 257 successful builds (CLI plus 256 fixture projects), zero compiler/package/MSBuild warning lines and zero error annotations.
- Code `9e6d69b`: [Release 47004269429](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/47004269429), both Windows and Linux jobs successful.
- Documentation `7bdf5e5`, identical production/test code: [Recovery 47004349055](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/47004349055), all five jobs successful.

The final documentation-only receipt commit skips CI; it changes no production code, test code or workflow. No local .NET installation or execution was used. No branch merge was performed.

Recovery includes 183 allocator templates, 7,852 aggregate allocator assertions, 1,361 JobTemp assertions, independent native allocator CPU oracles, 4,472 ARM64 lane comparisons and 15,264 full-state SIMD cases. These establish the configured synthetic contracts; they do not assert full recovery of unavailable original game images or independently certify every caller-supplied manager domain.

## Historical checkpoint before bulk reconciliation

Recovery run [46992551647](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46992551647),
exact commit `2ccbf0c160b61be0ab4807cd4e2e86f3cca525cf`, completed successfully.
The log confirms zero compiler warnings, all configured recovery suites, the runtime
factory test, 31 reference-parking, 19 native-exception-input, 29 native-argument-capture, 21 metadata-slot-cycle, 20 metadata-provenance 31 interface-input, 38 registered-interface-target, 53 native-input, 233 native-unwind-resume, 78 native-managed-exception, 1,376 Burst-request-identity, 262 Burst-symbol, 55 Burst-managed-object, 610 Burst-delegate, 6,607 Burst-allocator, 1,581 linear-allocator, 347 region-tracker 1,499 dynamic-heap, 979 debug-allocator, 615 manager-copy, 1,092 dual/bucket and 95 allocator-base assertions, 816 native TLSF CPU calls with 33,543 checks, 924 native linear/atomic CPU calls with 15,910 checks, 632 native region CPU calls with 9,148 checks, 637 native heap calls with 11,230 checks, 1,022 native debug allocator calls with 19,243 checks, 34 native manager-copy scenarios with 990 checks, 789 native bucket calls with 13,476 checks and 375 deferred queue/thread calls with 6,742 checks, 72 native base-constructor calls with 3,240 checks, 4,472 ARM64 lane comparisons, 15,264 SIMD cases and the final struct-owner
CLR checks. Later integration batches below describe the code added since the older
baseline; this run verifies their configured regressions together.

The refreshed source-tree comparison at `2ccbf0c` enumerated **58 non-main origin heads**
and **337 distinct branch source paths absent under the same filename in main**.
These figures correct the earlier 57-branch count. They are not a count of missing
features: some paths contain logic already adapted into other main files, while
existing but different files can still contain unported changes. The inventory
records all branch heads and distinguishes identical, different, absent and removed
source paths. It must be combined with the adaptation notes and semantic review;
it cannot certify completion by itself. Test, packaging and documentation changes
remain within the original integration scope and are not counted by this source-only
inventory.

At this historical checkpoint PAP and Cars were still outstanding. The bulk reconciliation above supersedes that source-transfer status. Behavioral validation remains the completion gate.

## JobTemp allocator operations and warning-domain closure

Ported PAP's JobTemp constructor, allocation/resize/free/ownership/size methods,
arena selection/growth/release, backend wrappers, warning formatter and atomic
helpers in `4b9376a`. The shared base constructor remains in `UnityAllocatorBase`;
`UnityStringGrow` is carried with the JobTemp patterns until request formatting is
integrated, and must not be duplicated there. Thirty independent fixed templates,
67 bound graph edges, 12 caller-domain edges and 1,361 assertions verify the
adaptation. Recovery [46994091375](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46994091375)
and Release [46994091369](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46994091369)
passed for that commit. These are operation contracts, not a completed manager
construction or arbitrary-object provenance proof.

Main checks each atomic feature byte as mapped writable non-executable data. The
warning format must be the exact immutable string including its terminator in one
non-executable section. The literal helper reuses main's complete string-range
checks. All original warning flags, logging, exception behavior and native calls
remain present.

The upstream warning formatter checked its body and libc calls but left its actual
allocator, reallocator, destruction and logger identities unbound. Main requires
an explicit warning-domain callback for those four targets, with a separate
10,240-byte/alignment-16 bound derived from the native formatting scratch. This is
independent of the outer request and the existing label-8, 24-byte/alignment-16
bookkeeping callback. Both domain checks must succeed, and unexpected callback
exceptions propagate. When porting `UnityManagerSource`/`UnityManagerDomain`, bind
these actual warning targets and include their larger allocation bound; do not
supply an unconditional callback or equate a shape match with domain closure.

The native CPU fixture executes the real JobTemp constructor, allocate/resize/free,
contains/size, arena selection/growth/discard, atomic helpers and scoped mutexes.
Only the separately checked base constructor and backend reservation/commit/
discard/owner-query boundaries are modeled. It retains both atomic feature paths,
multiple simultaneously live regions and 160 seeded operations. The native
constructor reads a real modeled thread stack guard. Bounded individual requests
can still return null when fixed arenas are occupied; the oracle explicitly checks
all live bytes and the old resize header on these failures, without retrying or
substituting another allocator. The warning/logging execution path, concurrent
interleavings and complete manager object-domain construction remain separate.

## Allocator base construction and manager identities

Extracted PAP's `UnityAllocatorBaseConstructor` and `UnityJobBaseConstructor` from
`UnityJobTempAllocators`/`UnityJobTempPatterns` into main's `UnityAllocatorBase.cs`.
This is a shared prerequisite for JobTemp and the complete manager construction
proof. Main requires the singleton's full eight-byte cell to be aligned, mapped,
writable, non-executable, contained in one section and outside RELRO at both ends.
The actual lazy-initializer and owner-registration targets are returned only after
all checks pass; rejected proofs leave every output zero. The enclosing manager
proof must still authenticate those targets and their relationship to the objects.
This helper alone does not approve arbitrary allocator objects or complete JobTemp.

The independent fixture checks every instruction, the exact libc imports, returned
caller identities and storage boundaries. Storage negatives preserve the original
ADD operands and first establish that the complete body still matches. The first
CI attempt found a test relocation defect: the upstream template fixes both ADD
immediates, but the fixture had moved them. The fixture now preserves offsets
`0x880` and `0xC60`; production matching was not relaxed.

The ARM64 oracle executes the actual constructor with explicit manager callback
models. It checks existing and initially null singleton paths, observes that the
constructor reloads the published singleton rather than using the initializer's
return register, and verifies one registration of the original object. Nine name
lengths and four owner values cover the exact bounded copy, unchanged source,
16-bit owner storage, untouched surrounding bytes and callee-saved state. For
long names the native 64-byte copy does not append an invented NUL terminator.
Complete manager initialization, registration/free-list bodies, the embedded dual
tracker constructor and the rest of JobTemp remain outstanding.

Code commits `66c6703`, `d4e94de` and `2ccbf0c` are verified together by Recovery
[46992551647](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46992551647):
95 base-contract assertions, 72 real constructor calls and 3,240 CPU checks. The
combined allocator corpus now contains 153 templates and 6,607 aggregate assertions.
Release [46992551612](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46992551612)
also completed successfully for Windows and Linux at the same commit.

## Dual and bucket allocator contracts

Ported PAP's `UnityDualAllocators` and `UnityDualAllocatorPatterns` in `50c801a`:
complete dual allocation/resize/release/ownership/size routing, bucket construction,
allocation, expansion, commit, atomic free-node queues and deferred child release.
The operation graph binds the actual dynamic-heap children, embedded forwarding
tracker, root backend, libc copies, raw queue resize and scoped synchronization.
Caller proofs still establish initialized live objects, valid owned regions and
constructor call provenance; this is not complete manager object-domain recovery.
In particular, the dual constructor's base and embedded-tracker constructor calls
must be closed by the later construction proof before that domain can be approved.

Main validates all bucket/statistics atomic feature bytes through the existing
mapped-data proof. The queue seed must be the full aligned immutable pair `(2,0)`
in one non-executable section; the observed thread identity must be an aligned,
fully mapped eight-byte value in one non-executable section. Its runtime value is
not assumed constant. The independent fixture adds 29 fixed templates, 56 graph
edges and 1,092 dual/bucket assertions. Linear fixture enumeration now selects its
own corpus explicitly, so unrelated plain-pattern families cannot be mistaken for
linear allocator dependencies. The combined corpus has 152 templates and 6,575
aggregate assertions.

`01107be` executes the real bucket constructor, expand/commit/queue bodies and
allocation/resize/free/contains/size methods. Only base registration and backend
reserve/commit use explicit caller-domain models. Native initialization obtains the
private region and installs its actual vtable. The oracle checks exact capacity,
non-overlap, full old-capacity copying only into a larger allocation, unchanged
payload on failed migration, queue reuse, allocation accounting and bounded writes.
Both atomic feature modes and 160 seeded operations run. Recovery
[46989873708](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46989873708)
passes all configured checks with zero warnings: 789 bucket CPU calls, 13,476 checks,
two backend commits and 41 capacity copies.

`fa3f426` additionally executes actual deferred enqueue/grow/drain bodies and native
thread selection. Private array growth uses the original raw realloc wrapper;
the already separately tested child heap release is an explicit boundary model
checking exact child identity and pointer order. The test queues 370 pointers,
requires three growths and two drains, checks maximum-count retention, lock release
and untouched payload bytes. This does not substitute for full manager/TLS object
provenance or a concurrency model. Recovery
[46990236350](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46990236350)
passes all configured checks with zero compiler warnings for `fa3f426`, including
375 deferred queue/thread calls and 6,742 checks. Both Windows and Linux jobs in
[Release 46990236468](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46990236468)
pass for the same commit. JobTemp, manager/TLS construction
and lifetime domains, and full Burst routing remain outstanding.

## Manager copy and release contracts

Ported PAP's `AllocatorFallback` and the five remaining `AllocatorFallbackPatterns`
in `e04f7f4`, retaining main's existing ownership dispatch templates and corrected
dynamic-heap behavior. The complete native manager copy path authenticates its
owner lookup, release, try-release, inactive release, libc copy/free identities and
scoped synchronization. Shared allocator-selection and fallback-label call edges
must agree. The returned record identifies the actual allocation, selection, TLS
and release boundaries that the enclosing object-domain proof must still bind.
This graph proof alone does not approve arbitrary objects from the registry.

The independent ELF fixture requires every instruction in all five bodies and
checks every internal/import edge, shared boundary identity, relocated endpoint
publication, failed-query output reset and synchronization dependency. Separate
caller obligations intentionally remain executable but unauthenticated endpoints
in this fixture, so the tests cannot mistake a matching graph for a complete
manager object-domain proof.

`07254ff` adds ARM64 execution of the original manager bodies with explicit models
only at those deferred caller boundaries and libc operations. It checks exact
argument forwarding, masked labels, actual returned pointer identity, minimum
prefix-copy length, tail/source preservation and copy-before-release ordering.
Owner lookup covers the embedded region registry, registered allocator scan,
bootstrap, custom domain and TLS, including unknown ownership. Nullable allocation
failure must skip lookup/copy/release; inactive release frees only a discovered
owner, while the active unmatched path retains the original raw free. These tests do not claim that
manager construction, TLS writers or the full allocator object domain are complete.
The static fixture passes 615 manager assertions across five templates, 12 internal
edges and nine deferred boundary edges; the combined corpus has 123 templates and
5,579 aggregate assertions. Recovery
[46985991036](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46985991036) verifies
the production port with zero warnings.

The CPU checks establish three native distinctions that the boundary model must
preserve. Label 165 is terminal; label 159 recurses through Release with the original
context and flags (`8bdd8c4`). A direct public Release entry receives an unmasked
label, then passes the masked value to TryRelease (`27da057`). Both active-state
checks read manager byte 5: inactive unmatched release leaves the pointer alone,
whereas active unmatched release calls raw free (`5dd3ca5`). No production branch
was changed to accommodate the fixture.

Recovery [46988363653](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46988363653)
passes all configured regression/CPU/CLR checks with zero warnings for exact code
commit `5dd3ca5`, including 34 native manager scenarios and 990 checks. Both Windows
and Linux jobs in
[Release 46988363530](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46988363530)
pass for the same commit. Dual/bucket/JobTemp allocators and full manager/TLS object
construction and lifetime proofs remain outstanding.

## Debug allocator contracts

Ported PAP's `UnityDebugAllocators` and `UnityDebugAllocatorPatterns` in `5a36fb4`:
complete allocation/resize/free/contains/size and self-dispatch ownership slots,
raw malloc/realloc/free/calloc wrappers, padding/header reconstruction, radix
tracking and scoped recursive mutex/futex paths. Actual libc import identities,
shared tracking helpers and the single native statistics counter are bound across
all relevant call edges. Object construction and manager reachability remain
separate caller obligations.

Main additionally validates every atomic CPU-feature byte as mapped writable
non-executable data, using the existing complete-body atomic proof. The native
statistics counter must fit its full aligned width in one writable data section
outside RELRO, including its final byte. The independent fixture adds 29 native
templates, 57 graph edges and 979 debug assertions, covering every instruction,
call/slot role, unsupported request bounds and counter/feature storage boundaries.
The aggregate allocator fixture now contains 118 templates and 5,309 assertions.
Its unresolved native-call sentinel moved to `0x1F300` so the expanded libc import
table cannot accidentally turn an unauthenticated edge into a valid import.
Recovery [46984000835](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46984000835)
and both Windows/Linux jobs in
[Release 46984000896](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46984000896)
verify the production port and configured regression fixtures.

`6261065` adds actual ARM64 execution of the debug allocator and radix tracking,
with independently modelled libc allocation/copy operations, real header/padding
moves, fixed-alignment payload preservation, exact ownership, scoped locks and
bounded owned-memory writes. `3bca227` explicitly distinguishes the native resize
failure edge: tracking is removed before libc realloc, so failure retains raw
bytes but does not restore the old radix entry. The proof does not claim unchanged
ownership on that edge or invent re-registration. Recovery [46984675988](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46984675988)
passes all configured checks with zero compiler warnings for exact code commit
`3bca227`. The debug CPU fixture executes 1,022 native calls and 19,243 checks,
including 59 padding moves, 916 thread-owner reads, two failed allocations, one
failed resize and 160 seeded operations, with both LSE and exclusive-loop modes.
It deliberately tests different eight-byte-aligned raw placements to exercise
padding relocation. Successful resize, low-address radix tracking and uncontended
locking execute natively; high-address radix-table growth and contended futex paths
retain complete-body/graph coverage but are not claimed as CPU-executed here.
[Release 46984676104](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46984676104)
also passes both Windows and Linux jobs for the same `3bca227` commit.

## Dynamic heap contracts

Ported PAP's `AllocatorDynamicHeap` and `AllocatorDynamicHeapPatterns` in `30da6c3`, including
complete allocation/resize/free/contains/size implementations, TLSF and region
tracker links, pool acquisition/initialization/decommit/release, recursive mutex
paths and lazy TLSF control initialization. The caller still supplies the initialized
object domain, null bucket, owned pools, live payloads and fixed alignment. The
original error and synchronization paths remain in the authenticated bodies.

Main requires the manager singleton's full aligned slot in writable non-executable
data outside RELRO. The fixture adds 17 independent native templates, explicit call
edges, per-instruction rejection and manager/tracker/ABI bounds. Its complete CIE/FDE
storage now lives apart from code and literal data, with a second executable section
for the growing corpus. Existing CPU oracles map both code sections. Recovery run
[46979929330](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46979929330) passes
1,498 heap assertions across 17 templates and 68 call edges, plus the existing
regressions. The combined allocator fixture now contains 89 templates.

`16f64d0` adds direct ARM64 execution of heap control/region initialization,
allocation/size/contains, in-place resize and free over a real native TLSF pool and
native tracker metadata. It enables the actual thread-safe mutex path and checks
payload identity, non-overlap, failed resize ownership, pool allocation counts and
allocated-byte accounting through seeded operations.

The CPU run exposed a wrong upstream contract: when TLSF cannot grow in place,
`UnityHeapReallocate` invokes its original allocate/copy/free path and may return
a replacement pointer. `327ccd9` authenticates the previously unchecked memcpy at
instruction 171 and corrects the proof commentary. The opcode/control-flow fixture
requires that extra import edge; CPU checks now require actual pointer movement and
prefix preservation, rather than incorrectly expecting every blocked resize to fail.
`9cccf3b` injects failure at the next free pool's actual commit boundary, then executes
the original AcquirePool and heap failure paths, checking both old payload ownership
and restoration of the region's free-index metadata. It does not simulate a new
region reservation when the initialized region still contains free pool indices.

Recovery run [46981727920](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46981727920)
passes 1,499 heap assertions / 69 edges and 637 native heap calls / 11,230 checks,
including 298 thread-owner reads, 13 replacement copies, one explicit failed commit
and 160 seeded operations. Successful new pool commit/decommit paths retain complete
body/graph coverage but are not claimed as CPU-executed here. `d890ff5` additionally
keeps the original CPU fault and PC in diagnostics without trying to read an unmapped
instruction address. Final Recovery run
[46982368583](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46982368583) for that
exact commit passes all configured regression/CPU/CLR checks with zero compiler
warnings. [Release run 46982368558](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46982368558)
passes both Windows and Linux jobs for the same commit. Dual/JobTemp allocators and manager/TLS object domains remain
outstanding; debug allocator progress is recorded above.

## Region tracker contracts

Ported PAP's `AllocatorRegions` and `AllocatorRegionPatterns` in `e714905`: complete root and
forwarding vtables, page reserve/release/commit/decommit graph, region lookup/owner
projection and radix registration with exact allocator/import/counter identities.
The caller must still establish each tracker's initialized object and forwarding
root domain. No arbitrary virtual target becomes an allocation primitive.

Main explicitly binds both registration accounting references to one known pointer,
and requires indirect writable atomic counters to be aligned, mapped and outside
RELRO. Extended the native ELF fixture with 15 fixed independent bodies and 21
call edges; relocated its unwind header and bounded body/FDE storage so the larger
corpus cannot overlap metadata. Added complete-instruction rejection, root-domain,
vtable, import, counter-identity/alignment/permission and section-boundary tests.
The first CI run rejected the fixture's proposed 1,024-byte body stride because
`UnityPageReserveCore` is 1,072 bytes. `a2d3a57` increases the stride to 1,536 bytes
and retains explicit code/FDE boundary checks. It adds an independent range model
against native registration, owner/lookup and forwarding execution: radix-page
boundaries, saturated 255-granule backward traversal, exact parent/child identity,
120 seeded interior probes, unregistering, and a second publisher winning the native
CAS. The losing page alone is freed, with its counter increment reversed while the
winning publisher's page and accounting remain intact.

Recovery run [46978709068](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46978709068)
passes all 347 tracker assertions, 632 native region calls / 9,148 CPU checks and
all existing configured regressions with zero compiler warnings. The combined
allocator fixture now checks 72 native templates. [Release run 46978708517](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46978708517)
passes both Windows and Linux jobs for the same commit. Dynamic heaps are now integrated above; higher
manager/TLS domains remain outstanding.

## Linear allocator and synchronization contracts

Ported PAP's complete `UnityLinearAllocators` and `UnityLinearAllocatorPatterns` in `ea9466e`,
plus the shared TLS slot/import-thunk helpers extracted from `UnityEnvironment`.
The request contract binds allocate/resize/create to one TLS key, the constructor's
immutable vtable, the exact free/size implementations, and the backend's complete
page extension, lock, atomic and futex graph. Caller proofs of initialized object
ownership and all TLS setters remain required; this does not remove synchronization
or assume that a failed allocation succeeds.

Main additionally requires the full TLS sentinel width in writable non-executable
data, aligned immutable vtable entries fully contained in one section, aligned code
targets and mapped writable non-executable feature bytes for both native atomic
implementations. Ordinary read-only vtables and relocated RELRO vtables are both
supported. The fixture extends the existing ELF with 23 independent native bodies,
26 explicit edges, per-instruction negatives, invalid key/vtable/feature domains and
request bounds. A separate ARM64 CPU oracle exercises owned allocation, resize
prefix retention, original memcpy, out-of-order free and explicit capacity failure.
The first Recovery run, [46975689404](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46975689404),
passed all configured regressions and the allocation CPU oracle. The expanded atomic
oracle in `b913f9d` exposed a test environment mismatch: Unicorn 2.1.4 defaults to
Cortex-A72, which does not support LSE CAS. `78134f3` selects the LSE-capable MAX
model before initialization, as defined in the [pinned Unicorn CPU source](https://github.com/unicorn-engine/unicorn/blob/2.1.4/qemu/target/arm/cpu64.c).
It also requires the A72 negative control to fail exactly at the original LSE CAS
instruction. Both LSE and exclusive-loop paths remain mandatory, and CPU failures
now include the native function, arguments, PC, opcode and CPU model. Recovery run
[46977111801](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46977111801) verifies
all 1,581 linear contract assertions and 924 native calls / 15,910 CPU checks,
including 25 real resize memcpy paths, 320 seeded operations, both atomic modes and
the exact A72 rejection. The existing TLSF oracle and all configured CLR/recovery
checks also pass with zero compiler warnings. [Release run 46977112013](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46977112013)
passed both Windows and Linux jobs for the same commit. Region tracking and dynamic heaps are now integrated above; debug/dual/
JobTemp allocators, manager domains and the full TLS setter proof remain outstanding.

## Guard-page and TLSF allocator contracts

Ported PAP's `AllocatorDefaults`, `AllocatorDefaultPatterns`, `AllocatorTlsf`,
`AllocatorTlsfPatterns` and `AllocatorBufferBounds` in `646d9f4`. Extracted the
self-dispatching ownership helpers from `AllocatorFallback` into `AllocatorOwnership`;
the manager copy/release fallback graph itself remains outstanding. Guard-page
allocation requires the complete allocate/reallocate/free/contains/size implementations,
matching counters, page reservation/protection/release graph and exact imports. TLSF
requires the complete aligned allocate/resize/free graph, split/merge/free-list
operations, pool registration/removal and exact control layout. All original failure
branches remain part of the authenticated bodies. The future caller must independently
prove initialized objects, non-overlapping owned pools and still-owned payloads.

Main requires complete non-executable writable ranges for mutable literals/pointees
and aligned allocator tables and native targets. The fixed test corpus covers 34 native
templates, exact immutable literal values, vtable slots and required graph edges.
Boundary tests cover buffer alignment/size domains and debug-header prefix retention.

CI additionally executes the authenticated TLSF instructions with Unicorn. This checks
actual allocation alignment and non-overlap, control/pool write boundaries, callee-saved
registers/SP, payload retention during shrink/growth/failure, random allocation/free
sequences, coalescing, pool removal and the original invalid-control diagnostic path.
It is separate from the C# template matcher and does not execute game or host native
libraries. The initial CPU run exposed an incorrect test expectation near full pool
capacity: native free-bucket search rounding can reject a request even when its byte
count fits the physical free block. Fix `3a856cd` checks the exact coalesced block size,
retains that near-capacity refusal, and verifies successful allocation within the bucket
bound. The production allocator proof already reserves slack for this behavior.
Recovery run [46973639097](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46973639097)
passed all 2,004 allocator assertions (34 templates and 57 graph edges), 816 native TLSF
calls with 33,543 checks and 320 seeded random operations, plus the existing recovery,
hash, ARM64 and CLR suites, with zero compiler warnings. Release run
[46973639060](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46973639060) passed both
Windows and Linux jobs for the same commit. Region tracking and dynamic heaps are now integrated above;
linear/debug/dual/JobTemp allocators, manager object-domain and TLS lifetime integration
remain outstanding.

## Burst delegate description and reflection identity

Ported PAP's `BurstAotBindings.DelegateDescription` and six complete Unity body
patterns in `22053c1`, together with the shared native metadata/PLT/helper bindings.
The contract requires the frozen Unity image, exact object/class and reflection
projection APIs, complete method-name lookup and invoke/marshalling bodies, actual
API publications, and the previously authenticated managed-object slot protocol.
The class-side proof checks the core Delegate/MulticastDelegate hierarchy, unique
getters, the exact virtual slot and implementation, original RuntimeMethodInfo usage
tokens and the native method-object API's local PLT binding. It preserves all
original failure paths and assumes only the fresh unicast delegate established by
its future caller; it does not apply to arbitrary incoming delegate instances.

Main additionally checks the supplied Unity image identity at this entry, rejects
unaligned or non-ARM64 PLT stubs and requires a successfully decoded initialization
byte address rather than allowing two absent addresses to compare equal. Existing
native body, RELRO and immutable symbol checks remain shared.

The test fixture uses complete primary/Unity ELF bodies, real CIE/FDE and RELRO
records, original metadata usage tokens, model types and vtable entries. It does
not inject successful proof answers. The fixed instruction corpus is separate from
production pattern objects. Tests exercise the complete positive description chain,
metadata and API identity mutations, every mandatory API publication and every
instruction in the required primary/Unity bodies. The previous object-slot fixture
is now shared with its existing suite. Recovery run
[46971225972](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46971225972) passed all
610 new assertions, the existing 262 symbol and 55 object-slot assertions, independent
hash oracle, recovery regressions, ARM64 CPU comparisons and CLR checks with zero
compiler warnings. Release run
[46971225242](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46971225242) passed both
Windows and Linux jobs for the same commit. Full request routing and the allocator,
object-domain and TLS protocols are still outstanding.

## Managed object slot and GC bitmap protocol

Ported PAP's `BurstAotBindings.ManagedObjects` in `ab9ea1c`. It requires the frozen
Unity image's authenticated `il2cpp_gc_wbarrier_set_field` slot and the primary
image's actual export, complete forwarding/store/barrier/atomic bodies and full
mapped writable GC bitmap. The original object is stored exactly once; both LSE
and exclusive-loop paths only OR the selected bitmap word. Flags remain unconstrained
because both complete native paths are matched. Main additionally requires alignment
of the enable flag and atomic bitmap words. The caller must still independently prove
private destination ownership; this contract does not establish arbitrary pointer
validity, skip original calls or mark them non-throwing.

Extracted the previous symbol fixture and fixed instruction corpus into shared test
files. The new suite binds an actual hashed Unity ELF, constructs primary CIE/FDE
ranges and the full bitmap extent, mutates every required instruction and checks
input-image identity, missing publication/export, wrong API/callees, mutable or
executable data, shortened function ranges, bitmap alignment and its final byte.
No proof result is injected into a cache. Symbol import/export maps are fixture loader
inputs, while native bodies, bindings and range proofs use the production readers.

Recovery run [46969668790](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46969668790)
passed all 55 new assertions, the shared 262-assertion symbol suite, independent hash
oracle, existing recovery regressions, ARM64 CPU comparisons and CLR checks with zero
compiler warnings. Release run
[46969668651](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46969668651) passed both
Windows and Linux jobs for the same commit. Delegate description was integrated in the later batch above; full request routing,
allocator/object-domain and TLS consumers remain outstanding.

## Unity symbol publication and internal-call registration

Ported PAP's `BurstAotBindings.UnitySymbols` and its four complete native body
patterns in `be7bdbb`. API identities require the actual publication sequence,
unique name/slot/loader association, complete loader and lookup bodies, and exact
`dlerror`/`dlsym` import identities. Internal-call identities require the original
name/entry registration sequence and a complete registration helper whose bound
slot belongs to `il2cpp_add_internal_call`. Conflicting registrations are rejected;
repeated publication of the same identity is accepted. Names alone do not prove a
binding, and this foundation does not yet select or rewrite a Burst call.

Main additionally requires executable aligned API thunks, an entire pointer-sized
publication within a writable non-executable section, and an immutable terminating
NUL for native strings. Internal-call scanning caches negative results only after
it completes, so unexpected exceptions cannot poison subsequent lookups with an
in-progress negative entry. Existing exact-function and relocation-index checks
remain in the shared native body matcher.

The regression builds actual ELF sections, CIE/FDE ranges, loader/lookup/registration
instructions, API pointer slots and native string bytes. Its fixed instruction
corpus is separate from production pattern objects. It mutates every instruction
in all four required bodies, publication and registration sequences, and exercises
ambiguous identities, duplicate identical identities, wrong imports, mutable names,
wrong pointer sources and section/function boundaries. The initial positive case
exposed an overly strict new string check: ELF's `IsReadOnlyAfterLoad` denotes RELRO,
not ordinary read-only `.rodata`. Fix `7c7e09d` applies that check only to writable
sections and supplies the fixture's actual GOT pointer through a real RELRO segment.
Recovery run [46968483137](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46968483137)
passed all 262 new assertions, the independent hash oracle, existing recovery suites,
ARM64 CPU comparisons and CLR checks with zero compiler warnings. Release run
[46968483000](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46968483000) also passed
both Windows and Linux jobs for the exact same commit.

## Burst request identity foundation

Ported PAP's `BurstAotBindings.RequestIdentity` in `69db86e`. Request identity uses
assembly-qualified declaring and parameter types, the native nested-type separator,
ordered parameters and the native assembly formatter's culture/token/flag conventions.
It deliberately excludes return types and parameter names, unlike the human-readable
long export label. Only the recognized 192-to-16,384-byte SpookyHash V2 long path is
admitted. Generic or ambiguous identities, unsupported signature shapes, malformed
names and unsupported lengths remain rejected. Main adds a bounded visited set for
declaring types so malformed cyclic metadata cannot loop during name construction.

The hash regression uses Bob Jenkins' public-domain C++ reference independently of
the production C# algorithm. Original sources are available at
[SpookyV2.cpp](https://burtleburtle.net/bob/c/SpookyV2.cpp) and
[SpookyV2.h](https://burtleburtle.net/bob/c/SpookyV2.h). The direct download was denied
by the local network policy; the vendored copy comes from the pinned
[DomainTools/spooky revision](https://github.com/DomainTools/spooky/tree/a8c2a770163b8b644b02d5e993a3182601ad1e22),
with download SHA-256 identities and whitespace-only normalization recorded in
`tests/Fixtures/SpookyHashV2/SOURCE.txt`. CI compiles this fixed copy rather than
downloading a moving reference. Cases cover all tail positions, block boundaries,
maximum size, UTF-8 bytes and a complete assembly-qualified request signature.
Recovery run [46966005353](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46966005353)
passed all 1,342 independent hash comparisons and 1,376 request-identity assertions,
as well as all existing recovery, CPU-oracle and CLR suites, with zero compiler warnings.
Release run [46966005043](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46966005043)
completed successfully for the same commit, including its Windows and Linux jobs.

This supplies the request-key computation used by Burst registration; it does not
select a registration by itself. The native formatting, request-routing, object-domain,
allocator and TLS protocols still need integration before the full binding proof can
use it to authorize a target.

## Managed exception bridge protocol foundation

Ported PAP's `NativeManagedExceptionContract` and extracted the shared native
`BurstAotBindings.Pattern` / `Body` matcher into `BurstAotBindings.NativeBodies`
in `d46e6b5`. The matcher requires an aligned complete LSDA-free function range
inside an executable section, exact instruction words except declared relocations,
code targets for linked calls and local destinations for internal branches. Invalid
or overlapping pattern indices are explicit argument errors.

The bridge proof requires the original complete catch-tail and exception-table shape,
immutable wrapper RTTI and action/type data, exact catch/throw/terminate imports,
the runtime raise protocol and the authenticated native unwind resume implementation.
Both rethrow arms must call the same body and use the same wrapper identity as raising.
The object-preparation prefix proves only a dominating access of the original exception;
it does not summarize the rest of preparation. The caller remains responsible for
identifying the protected managed/engine operations. This proof neither rewrites EH
instructions nor classifies arbitrary native wrappers as managed bridges.

Main rejects unaligned bridge/preparation entries. Unexpected proof exceptions include
the bridge address and original exception, and remove the in-progress cache marker
instead of turning the defect into a permanent negative answer. Expected incomplete
native evidence remains an ordinary refusal to prove the contract.

The fixture shares the previous complete unwind ELF builder. It adds real zLR CIE/FDE,
LSDA call-site/action/type data, wrapper RTTI, raising/rethrow/terminate bodies and
symbol identities. Every required protocol instruction and critical identity boundary
has a negative mutation. Recovery run
[46964548152](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46964548152) passed all
78 new assertions, the shared 233-assertion unwind suite and every configured recovery
regression with zero compiler warnings. Release run
[46964548246](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46964548246) also completed
successfully for this commit (Windows release and Linux jobs), publishing v0.3.73.
Full Burst request-routing remains outstanding;
this adds its exception-protocol prerequisite, not the complete registration chain.

## Native unwind resume identity foundation

Ported PAP's `Arm64/NativeUnwindResume` in `536e601`, with additional boundary
coverage in `31d4464`. The proof checks the complete resume entry, its context saver,
normal and forced phase-two bodies, matching callee roles, exact reporting imports,
`__sF` relocation identity and read-only diagnostic strings. The entry and both
phase bodies require exact LSDA-free unwind ranges. Main additionally rejects
unaligned entries and phase bodies outside executable section boundaries.

The source contract is cross-checked against LLVM's
[`UnwindLevel1.c`](https://llvm.googlesource.com/llvm-project/+/refs/tags/llvmorg-7.1.0/libunwind/src/UnwindLevel1.c):
resume captures a context, chooses the ordinary or forced phase from the exception's
private field, then aborts if unwinding returns. This is an identity proof for the
recognized ABI implementation, not a generic assertion that entry registers are unread.
The existing lifter's call shape and exception behavior are unchanged by this foundation.

The fixture constructs a complete ELF with real FDEs, encoded resume/context instructions,
the two phase templates, relocated calls and reporting literals. It tests successful
relocation, corruption of every instruction, changed strings/imports/roles/ranges,
non-executable phase bytes, selector/stop-parameter identity and FP context offsets.
Recovery run [46962985382](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46962985382)
passed all 233 new assertions and all configured regressions with zero compiler warnings.
`NativeManagedExceptionContract` and the cleanup-equivalence consumer remain outstanding;
they must be integrated before this identity proof enables those recovery paths.

## Explicit native dependency identity integration

Ported PAP's `ProgramAnalysis.NativeInputs`, `ProgramAnalysis.BurstPackage` and
Lab native-input options in `ac7cd4e`. Burst and Unity dependencies are explicit
ARM64 ELF files with required SHA-256 identities. Binding copies and validates
bytes without loading or executing native code. A package additionally requires
both bound images, a unique ARM64 library directory and byte-for-byte matching
Burst/Unity entries. The package retains the complete immutable ARM64 library set.

The first native-proof input query or `ProgramAnalysis.Fork` seals all input slots,
including absent ones. Forks share the exact dependency snapshots and cannot bind
a different universe later. Rebinding the same canonical path and hash returns the
already frozen identity; it deliberately does not reread a subsequently changed
file. Conflicting identities, late binding, invalid hashes, ABI mismatches and
ambiguous package entries throw explicit errors. Main adds file/expected/actual
context to hash mismatches and file/architecture context to ABI mismatches.

Lab analysis commands accept paired `--burst-image` / `--burst-sha256` and
`--unity-image` / `--unity-sha256` options. The optional `--burst-package` /
`--burst-package-sha256` pair requires both images. Both helper-discovery and symbol
input paths bind these dependencies before returning the analysis. Unsupported
commands, missing values, repeated options or unpaired identities fail explicitly.

The new `NativeInputs` fixture validates real ELF/ZIP bytes, immutable snapshots,
failed-bind state isolation, complete library sets, fork sealing and Lab parameter
parsing. Its project reference also brings Lab into the warnings-as-errors CI build.
Recovery run [46961077449](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46961077449)
passed all 53 new assertions and every configured regression with zero compiler warnings.
Windows release run [46961077422](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46961077422)
also succeeded for the same commit and published v0.3.70.
This supplies input identity infrastructure only: Burst request/registration and
allocator protocols, bounded vector/iterator proofs and fixed-pointer carriers
remain outstanding and are not claimed as enabled by these bindings.

## Registered interface targets and early reference lifetime integration

Ported PAP's `RegisteredInterfaceTargets` and `MethodPipeline.InterfaceReferenceParks`
in `93c8a78`. The original indirect-call snapshot now bounds closed indirect aggregate
accesses and excludes ABI-absent captures. Shortening a reference lifetime additionally
requires the independent native-body non-retention proof for every registered target.
The dispatch, its receiver and hidden descriptor, and the original lookup effects remain
intact. Changed inputs, slots, call identity or block membership invalidate the snapshot.

Target enumeration requires a complete ARM64 ELF registration: original module pointers,
image/assembly coverage, type and parent identities, interfaces, interface offsets and
vtable entries must agree. Concrete implementations must have registered code addresses
and compatible physical ABIs. Imported types, open generics, value-type adjustors,
runtime array interfaces and incomplete registrations remain unproved. Main's two
fully shared ABI flags are checked independently. The target cache includes the ABI
identity; another contract for the same interface/slot cannot reuse its authorization.
Unexpected registration-reader failures throw with code/metadata addresses and version;
duplicate registered module addresses are explicitly rejected before dictionary creation.

The new fixture constructs mapped registration bytes and metadata/model tables for two
concrete implementations, without setting a cached completeness result. Its 38 assertions
cover complete enumeration, registration/ABI/target rejection, exact aggregate extent,
unused captures, all-target native non-retention and invalidated original inputs.
Recovery run [46959907763](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46959907763)
passed all configured suites with zero compiler warnings. Windows release run
[46959907933](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46959907933) also succeeded
for the same commit, publishing [v0.3.69](https://github.com/kudeed/Rewind-IL2CPP/releases/tag/v0.3.69).

This does not complete private-frame feedback. Upstream `MethodPipeline.PrivateFrameProofs`
depends on `HirBuilder.FixedPointerCarriers`, `HirBuilder.IndexedStackBuffers`,
`HirBuilder.InitializedStackAllocations`, `NativeBoundedIterators`, their bounds proofs
and HIR rebuild integration. Those components still need reconciliation. The general
full-sharing logical-storage extent helper is also outstanding; this interface path
rejects fully shared ABIs and uses the positive size of a closed physical indirect argument.

## Reference parking lifetime and exception proof integration

Ported PAP's `ParkedAddresses` reaching-definition analysis in `0066a3f`, with the
unproved-handler storage correction in `91fe749`. The existing late pipeline now
handles unknown call extents conservatively, including pointers more than 256 bytes
below the parking cell and pointers into its interior. Exact zero, untaken and
bounded disjoint extents remain usable proofs.

The early-pass API can preserve exact incoming reference identities, distinguish
call-site exception inputs from block-exit writes, and end a former cell lifetime
only after an independent non-retention proof. Partial writes, observers, exported
aliases and handler reads without a demonstrated native entry retain storage.
Private-store proofs are consumed against one unchanged IR snapshot at a time.

`Rewind.Analysis.ParkedAddresses.Tests` exercises the production pass with positive
and negative extent, identity, lifetime and exception-order fixtures.

The follow-up native exception-input port (`4ac7914`, `bcbcdd1`) connects the early
API to `MethodPipeline.Lift`, before helper normalization. ARM64 region planning
records original instruction words, complete LSDA coverage and nearest landing
regions; the pipeline binds only original IR call nodes. Same-PC clones, changed
targets, deleted/detached calls, changed ancestry and incomplete functions cannot
borrow that proof. Outer protected handlers remain possible observation edges.
An exact LSDA-free unwind range provides the separate no-local-handler case.

`Rewind.Analysis.NativeExceptionInputs.Tests` exercises native input construction,
identity rejection, LSDA boundaries, ancestry and the production early pipeline
helper with a real byref ABI parameter. Interface target contracts and the
original-reference snapshot required by later interface recovery remain outstanding.

## Complete native argument non-retention

`NativeArgumentCapture` ports PAP's complete raw-body argument tracking and connects
it to early reference parking. Ordinary loads and writes through the pointer are
separate from publishing that pointer. Derived integer/FP/phi representations stay
tainted; address stores, observed return lanes, unknown operations and unproved
forwarding reject the proof. The source body must have exact ARM64 ELF unwind bounds,
no local exception handlers, complete raw lifting and validated return control.
Both main fully-shared ABI modes are rejected. A bounded write extent alone still
does not establish non-retention.

Scoped queries that exclude a body recheck forwarding chains even when an ordinary
query has cached success; scoped failures do not poison unrestricted summaries.
Unexpected analysis exceptions report the method address/register instead of being
silently cached as negative answers. Direct address queries validate their physical
register kind/range. Registered interface dispatch remains unported and receives no
stronger non-retention contract.

`Rewind.Analysis.NativeArgumentCapture.Tests` constructs ELF/FDE-backed raw ARM64
bodies for reads, writes, published/stored/returned addresses, transformed addresses,
unsupported instructions, tail forwarding and excluded-body queries. Production
early-pipeline fixtures check both ending a former non-retaining call's lifetime
and retaining storage when that callee publishes the pointer.

## Grounded metadata slot address cycles

The interface-call contract chain needs metadata provenance before structural CFG
folding. Ported PAP's invariant-integer/phi and metadata-slot address proofs as
`Normalizer.InvariantIntegers.cs` and `Normalizer.MetadataSlots.cs`, retaining
main's existing `MetadataSlotAddress.TryConstantAdd` path. `CanonicalizeSlotLoads`
can now name one exact slot through a mutually recursive grounded phi family or
an agreeing select, without rewriting the address graph itself.

The new path requires full-width ordinary ARM64 LDR/offset-LDP provenance. Distinct
slots, ungrounded components, arithmetic through a cycle, dead or wrong-width
inputs and invalid predecessor relationships reject the proof. Main additionally
checks reciprocal/reachable/unique predecessors and mapped aligned slot leaves.
`Rewind.Analysis.MetadataSlotCycles.Tests` checks the production normalizer and
negative native-access boundaries. This is a dependency port; interface target
contracts, full dispatch input contracts and registered target enumeration
are still outstanding. The metadata/type provenance follow-up is described below.

## Generic metadata provenance for interface dispatch

Ported own-method ABI context, MethodInfo provenance, grounded method-slot phi
families, MethodInfo/class RGCTX descriptors and loaded-type checks. The pipeline
supplies its selected physical ABI and body instantiation to the normalizer;
context-free callers explicitly clear prior method context. A method at the same
shared address is not substituted for that identity. Main additionally rejects
dead values and malformed/unavailable phi inputs before recursive provenance paths.

The normalizer remembers the exact interface declaration carried by each original
slow lookup before CFG/metadata folding, and attaches it to the resulting
`InterfaceEntry`. HIR recovery consumes this proven declaration and requires a real
interface with a bounded slot. RGCTX class/array entries substitute the exact class
and method arguments; Type/Method/Constrained entries are not class pointers.
Loads and initializer effects are not forwarded or deleted by these queries.

`Rewind.Analysis.MetadataProvenance.Tests` covers own ABI, MethodInfo.klass,
generic RGCTX substitution, entry kinds/bounds, original-lookup identity,
method-slot cycles and context isolation. Fast/slow interface input contracts are integrated in the following batch.
Registered-target enumeration, class-readiness path rewriting and RGCTX guard
rewriting remain outstanding; their supporting provenance helpers are now present.

## Complete interface dispatch input contracts

Ported `Normalizer.InterfaceCallInputs` and `Normalizer.InterfaceSearchProof`,
adapting both fully-shared ABI flags and main's physical argument-slot model.
The existing interface normalization loop now trims captured inputs only after
proving the target code and hidden MethodInfo belong to the same complete lookup,
with the same receiver, declared interface and method slot. Required ABI inputs
and original lookup effects remain. Raw inspection exposes the same proof without
rewriting the original graph for the later parking integration.

The fast-path proof covers first-entry nonempty checks and bounded interface-table
walks. It checks ordinary native load widths, exact pair stride, matching-interface
success-edge dominance and the remaining-count recurrence. Main additionally
validates reachable/live call membership, unique physical slots and reciprocal,
available phi/induction edges. Acquire, wrong-width, mismatched metadata/receiver,
invalid loop steps/counts and malformed incoming edges reject the contract.

`Rewind.Analysis.InterfaceInputs.Tests` exercises slow-only lookup, fast/slow
merges, bounded search loops, raw inspection, production trimming and rejection
boundaries. Complete registration/target enumeration and interface-aware early
parking are still outstanding; this contract alone is not a non-retention proof.

## Verified integration baseline

Recovery run [46933806807](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933806807), exact commit `c167cd66e0c1d8c7b6114fe190982535096cd847`, completed successfully on 2026-12-02 UTC. It validates:

- CLI Release compilation with warnings treated as errors.
- All 21 self-contained recovery fixture projects in the workflow, including 593 runtime-field-value, 499 metadata-merge and 194 runtime-size assertions.
- ARM64 lane CPU-oracle comparison and 15,264 full-state SIMD cases, including reserved conversion refusal checks.
- Eleven struct-rvalue owner cases, 48 CLR comparisons, untyped-address rejection before evaluation and the original invalid-IL negative control.

Earlier “pending CI” notes below describe the status when each batch was imported. This run supersedes them only for the checks actually listed in the workflow at this commit. It does not establish full game-corpus equivalence, validate deferred branch features or complete the branch integration. Subsequent code changes require fresh CI evidence.

## CI feedback: metadata emission and runtime field indexing

- User-provided CI results passed fully shared ABI (9 positive / 35 negative), defaults, landing float, native call boundaries, and switch fixtures. Metadata merge boundaries and static runtime fields also passed. The metadata merge suite stopped CI with three failures; later suites are not implied to have passed.
- Fixed the missing `SFieldInfo` pointer classification in production address decomposition. Exact constant indexing now reaches `AddedRuntimeFieldInfo` through `Eval` / `AddSem`, with both forward and backward indexing covered; existing width, dead-node, and offset rejection checks remain.
- The two CLR emission failures shared a synthetic-model defect: `BodyEmitter` always creates diagnostic marker types and requires real `System.Object` and a string exception constructor. Bind both metadata-merge and runtime-size fixtures to the executing CLR's core-library definitions, including primitive types and `ValueType` needed by the double-bitcast pass. No production emitter requirements are bypassed.
- Preserve the exact `BodyEmitter` failure reason in both fixture assertions. CLR execution and compilation of these fixes remain pending CI; local validation is limited to diff and project-link checks, as requested.

## CI follow-up from authenticated run logs

- Recovery run [46932024659](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46932024659), commit `a15f8b6`, confirms metadata-merge (443 assertions), runtime-sizeof (194 assertions), metadata phi, receiver, double-bitcast, compare-exchange, delegate, relative-pointer and copy-matcher fixtures passed. It then failed the native try-prefix cyclic-scope assertion; later fixtures did not run.
- Run [46932703559](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46932703559), commit `2e49516`, and its Windows release both fail compilation: missing `HDeref.Unaligned` and references to PAP-only `HIndirectCall`. Carry unaligned semantics through HIR copies and production load/store emission, and adapt opaque-expression rejection to main's HIR representation.
- Validate exception-region ancestry independently of the LINQ sorting key selector. Single-gate inputs must reject cycles even if sorting does not evaluate a key; invalid and ungated regions are validated before prefix movement. Added negative fixtures and CLR unaligned load/store/adjacent-byte coverage. Run [46933201406](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933201406) confirms CLI compilation with warnings-as-errors now passes; fixture compilation then exposed a PAP-only `CheckedReceiver` slot in the aggregate negative case. Adapt that case to main's `Target` slot, which likewise cannot carry a value argument. Runtime fixes still await execution.

- Run [46933315120](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933315120) executes the complete aggregate field-write group successfully, including CLR stores and native-body/ABI rejection cases. The integer group stops at the generic owner: its direct internal entry omitted `RecoverAt`'s own-parameter context. Set and restore that fixture context without weakening production nameability checks; later integer cases and suites remain pending.

- Run [46933415239](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933415239) confirms all 593 runtime-field-value assertions pass, plus the new pointer-parts and index-arithmetic groups. Two direct-entry fixture defects remain: runtime buffer writes omitted instruction positions, and the unaligned test selected an overloaded copy method by name alone. Rebuild call positions/use maps and select the exact expression-copy signature; production validation remains unchanged.

- Run [46933498049](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933498049) passes all 499 metadata-merge assertions (including runtime field writes, index arithmetic, and actual CLR unaligned memory), 593 field-value assertions, 194 runtime-size assertions, and the corrected nested try-prefix/caught-exception suites. The landing fixture then hits an ambiguous `CallSite` import; narrow its compiler-services import to the sole `RuntimeHelpers` alias it needs. Windows release [46933201362](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933201362) also confirms the production compilation fixes pass packaging.

- Run [46933651863](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46933651863) passes the entire recovery-suite loop and ARM64 CPU-oracle comparison. The final struct-rvalue test reaches production call emission with its deliberately null model, which is incompatible with main's architecture-dependent emission. Supply an empty synthetic model and preserve the exact private Owner/Address entry, IL checks, CLR effects and aliasing comparisons; no emitter checks are disabled.

## Runtime reference type query integration candidate

- PAP `5df6b41`: port the complete ARM64 `IsReferenceOrContainsReferences` recognizer and managed-call recovery. The native body is anchored by the exported class-from-type wrapper, an exact generic-context accessor, and a known class metadata initializer; every instruction on both paths is checked.
- Preserve main's existing helper kinds and discoveries. Require an eight-byte pointer ABI for the native recognizer; require an exact direct call, a single pointer-width descriptor in the physical first integer argument register, and matching generic descriptor arity before lowering.
- Use only the unique public canonical core-library generic query with no added constraints or class constructor. Preserve reified own type parameters; reject unowned parameters, shared-body placeholder types, pointers, byrefs, ref structs and malformed generic arguments. Failed proofs retain the existing helper diagnostic.
- Add CI coverage to the existing metadata-merge suite: positive complete native body, twenty individual instruction mutations, incorrect accessor/export/initializer/boundary conditions, exact managed generic arguments, own-parameter handling, and invalid caller/type contracts. Local validation is static only; compilation and execution remain pending CI.

## Runtime-sized typed memory integration candidate

- PAP `5df6b41`: port runtime `sizeof` identity and complete typed block-copy/zero-fill recovery. Main's existing fully shared runtime-buffer path is preserved; the new path handles symbolic sizes with independently typed locations, including main's `SRuntimeBuffer` representation.
- Recheck immutable metadata reads instead of trusting a cached size after native read validation. Reject dead reads/address operands, acquire reads, truncated pointers, conflicting frame slots, untyped source bytes, mismatched types and nonzero fills. Do not infer a source type from the destination.
- Preserve signed-size meaning: known positive layouts and reference slots qualify; otherwise an exact strictly-positive dominating branch is required before signed widening. An unconstrained own generic parameter alone does not prove the signed size positive.
- Add the metadata-merge `runtime-sized-memory` CI group covering production block-op dispatch, copy/default HIR, invalid storage/read contracts, reified generic sizes, and positive-edge versus join/dead-comparison boundaries. Deferred array-address storage and the larger dynamic generic-frame port remain outstanding. Static checks only; .NET execution remains delegated to CI.

## Runtime field write overload integration candidate

- PAP `5df6b41`: integrate exact buffer-copy and integer-template overloads of `il2cpp_codegen_write_instance_field_data`. Replace main's unconditional conversion of argument three to the destination field type; the buffer overload must dereference independently typed source storage, while the integer template must already carry an integer value.
- Preserve main's separate complete native field-helper proof path. Require exact named signatures, registered helper identity, ARM64 ELF ABI, complete unique argument slots, valid field owner/type, ordinary mutable instance fields, and no observed return lanes. Tail calls must have a compatible void return and no surrounding exception region.
- Adapt the buffer path to use `WholeMemoryLocation` for both constant and symbolic sizes, so unknown or conflicting frame bytes cannot acquire a payload type. Reject static/literal/thread-static/readonly-invalid fields, dead operands, mismatched extents and malformed calls. Unproved overloads retain the original helper diagnostic rather than silently treating pointers as values.
- Add the metadata-merge `runtime-field-writes` CI group for production buffer dispatch, payload identity, integer specialization and invalid overload/storage/field/register contracts. The PAP aggregate-by-value writer and its native pair-register/body proofs remain outstanding. Local validation is static only; compilation and execution remain pending CI.

## Aggregate runtime field write integration candidate

- PAP `5df6b41`: integrate the sixteen-byte integer-pair field writer, complete ARM64 native-body verifier, and recursive storage-layout proof. The native verifier requires an LSDA-free bounded FDE, exact no-op size assertion, known field-address helper, ordered two-word store, typed write-barrier tail, balanced stack and restored callee-saved registers. Reject an intervening function start inside the body.
- The caller proof accepts only two original entry registers bound to one complete argument, with exact integer field coverage and no padding/overlap/reference/float reinterpretation. Cross-check live input edges as well as the use map; reject prior mutation, argument escape, unresolved expressions, materialization and main's speculative temporary records. Preserve the common field-owner/mutability and return-lane checks from the preceding integration.
- Port the source-based `Rewind.Analysis.RuntimeFieldValues.Tests` suite, covering scalar and aggregate HIR, real CLR writes/null/effect ordering, synthetic ELF unwind records, native body mutations, argument identity and lifetime boundaries. Adapt core-library binding and early value-type bases to main. Remove branch journal-based test skipping: both groups execute on every CI run and failures include the emitter's reason.
- Add the suite to recovery CI. Local diff, member/link and workflow checks only; compilation and all runtime/ELF fixture assertions remain pending CI. This integrates the aggregate writer deferred above; broader pointer-part and generic-frame recovery remains outstanding.

## Partial structure-pointer access integration candidate

- PAP `5df6b41`: integrate scalar-width pointer accesses through larger structures after main's exact scalar-field recognizer. Preserve native byte arithmetic and negative/large displacements; select a field only through main's unique-field, accessibility, readonly and protected-receiver checks.
- Cross-field, padding and element-boundary accesses over proved unmanaged layouts remain one unaligned scalar dereference of the original width. Managed-reference overlap, unknown layouts, inaccessible/byref-like types and malformed address plans remain explicit unknown places. No whole-structure read/write is invented for a scalar access.
- Reuse the recursive storage-layout proof introduced with aggregate field writers. Keep non-element index strides as exact scalar accesses; the subsequent index-arithmetic batch supplies wrapping-aware proofs, while extending field projection to non-element strides remains outstanding.
- Add `pointer-parts` CI cases for exact fields, negative and greater-than-32-bit offsets, cross-field widths, non-element strides, single index evaluation and managed-reference overlap rejection. Static checks only; .NET execution remains pending CI.

## Native index arithmetic integration candidate

- PAP `5df6b41`: integrate wrapping-aware divisibility, bounded native ranges, affine/shift coefficient proofs and guarded loop-counter ranges. Replace the old cancellation of multiplication operands with a quotient of the original saved SSA value, retaining width and signedness. Preserve main's dedicated packed signed-index idiom.
- Add a bounded graph grounding check before coinductive proofs: empty, dead, malformed and seedless cycles cannot justify a quotient; an outer seed does not validate an independent ungrounded cycle. Non-phi arithmetic requires all dependencies to be grounded.
- Add `index-arithmetic` CI cases for wrapping, signed/zero widening, truncation, exact shifts, affine expressions, grounded cycles, saved-value identity and live loop CFG boundaries. Pointer field projections still require the existing stride condition; address-domain multiplication alignment needs a separate proof.
- Static diff and reference checks only for this batch; execution remains delegated to CI.

## Original padding scalar-store integration candidate

- Cars `2c433cc`: integrate `OriginalPaddingFields` certificates, synthetic backing-field imports and original scalar padding stores. The certificate independently reconstructs sequential packing, validates original offsets, rejects overlap/generic/explicit-layout storage and proves aggregate size and alignment stay unchanged. Main additionally validates the synthetic field's identity, attributes, offset and scalar width.
- Connect the proof to main's existing `FieldPlace` store path: a store wholly inside an original alignment hole emits its captured bits through the certified field. An unproved padding store becomes an explicit unknown place. No original metadata row is added, no initialization assumption replaces the write, and the output declaration is required whenever its field is imported.
- Add the `original-padding` CI group covering identity reuse, invalid extents, overlap, declaration/layout mutation rejection, production store dispatch, actual CLR stored bits and original/padding offsets plus total size. Emitter dependencies expose the original owner, offsets and declaration requirement.
- Composite padding-copy plans, split-pointer frame stores and original zero-range helpers remain outstanding; those require the remaining frame-storage proof chain. This batch's compilation and runtime assertions await CI.

## Managed reference byte offsets and enclosing storage

- PAP `5df6b41`: integrate managed-byref byte arithmetic, enclosing inline-storage windows, selected-window intersection and exact saved-address provenance. Keep the pointer as a managed byref. Local/argument addresses, including captured and selected local addresses, retain their storage boundary.
- Require an ordinary matching native operation for new raw byte views. Reject unknown generic extents, managed byte views, invalid local offsets and overflowing window shifts explicitly. Carry current memory-operation context through address resolution without changing non-memory consumers.
- Integrate disjoint stack-address OR and exact field recovery through existing frame-reference phis. Validate live, reachable phi inputs; only grounded address graphs supply alignment facts. The [AAPCS64 stack constraints](https://github.com/ARM-software/abi-aa/blob/main/aapcs64/aapcs64.rst#6452stack-constraints-at-a-public-interface) justify the entry SP's low four zero bits; managed type alignment supplies none.
- Add CLR selected/captured adjacent-field reads, asymmetric/negative/overflowing window boundaries, captured-local escape refusal and native alignment tests. This batch awaits CI. Memory-part commit `bdda8fe` passed full recovery run [46938163844](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46938163844).

## Unmanaged array and storage memory parts

- PAP `5df6b41`: integrate exact scalar memory views spanning fields/padding inside proved unmanaged storage, including structure-array elements, established byrefs and noncompeting typed frame objects. Require ordinary matching-width ARM64 instructions, an intact extent and no barrier instruction in the native function; preserve unresolved places when proof fails.
- CI run `46937414248` exposed an existing field-parts path that accepted a read past the end of a structure-array element. Reject that extent before field decomposition, so a partial list of fields cannot stand for the full read. Extend CLR coverage to byrefs and typed frame storage, with competing/escaped frame extent rejection.
- Carry the unaligned marker through the existing typed-store retargeting path. Add production store/load and actual CLR byte-preservation tests at four unaligned offsets, plus rejection for managed contents, crossed element bounds, dead nodes, ordered/writeback/wrong-width operations, barriers and out-of-function instructions. This batch awaits CI.
- Wide primitive-array integration `e499ed6` passed recovery run [46936143190](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46936143190), including discarded-lane exception ordering.

## Adjacent primitive array reads

- PAP `5df6b41`: integrate wide array loads as complete ordered primitive-element snapshots, including a single-consumer read. Reject incomplete ranges, Boolean packing, mutable fields, effectful operands and late unplanned captures explicitly.
- Make parts materialization idempotent and rebind cached dependent lane expressions to saved values. Preserve the existing struct-owner capture implementation.
- Add actual CLR execution over signed/unsigned bytes, halfwords, words, characters and float bit patterns, followed by an aliasing store. Check full-range failure before that store and null failures. This batch awaits CI.
- Array-address integration through `44a84cf` passed full recovery run [46935476391](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46935476391), including production build rounds and CLR phi execution. Runtime-array length observation, wider memory-part handling and other branch features remain outstanding.

## Deferred array address integration candidate

- PAP `5df6b41`: retain array owner, native-width index and byte displacement as semantic values until a real memory or by-reference use. Copy ordinary owner/index values across phi edges; rebuild with learned plans and diagnose unsettled plans. Preserve snapshot rebinding and current-iteration ownership for the new representation.
- Require live, reachable, exact-width, grounded phi graphs and complete incoming alignment. Native subtraction/equality cancels only the same parameter owner. Runtime-sized products require the exact element type and a bounded index; a captured product is divided as captured, never reconstructed from a mutable old index.
- Keep main's stricter explicit non-null proof for array class metadata. Length-based null observations remain outstanding. Remove the former unchecked runtime-product cancellation from direct array access.
- Preserve main's narrow scalar array reads and remove both owner/index copies for unread array phis. Add complete production build-round coverage. CI run `46935171134` exposed output index truncation: `2^32` became zero. Adapt PAP's native-width index emission while retaining main's actual-stack-width inference. The [CLI array instruction contract](https://learn.microsoft.com/en-us/dotnet/api/system.reflection.emit.opcodes.ldelem?view=net-10.0) accepts native int; reject a 64-bit index on a non-64-bit target explicitly.
- Add CLR diamond execution, unselected-null and full-width bounds tests, plus incomplete, misaligned, dead, wrong-width, wrong-arity and ungrounded merge rejection. This batch awaits CI; reference-loop commit `fc455c2` passed recovery run [46934892208](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46934892208).

## Reference snapshot loop regressions

- Port PAP's actual HIR materialization regressions to main's one-argument entry and project references. Validate the current phi ownership barrier, dominated load rebinding, independent dependency routes, native instruction order, and thirteen invalid ownership variants without weakening assertions.
- Add the suite to recovery CI with warnings as errors. These synthetic SSA tests complement the CLR address snapshot tests; they do not establish game-corpus coverage. Execution awaits this commit's CI.

## Native reference snapshot integration candidate

- PAP `5df6b41`: integrate the prerequisite reference-address snapshot and SSA rebinding logic. A previously cached expression is not treated as a saved native value; materialization captures the original value once, including loads from mutable local/argument storage. Preserve main's pointer snapshot emission bookkeeping.
- Capture reference address ingredients as ordinary values, deferring null/bounds observations until the real dereference. Rebind only proven dominated SSA descendants without mutating shared expressions or sibling definitions. Reject dead input graphs, ambiguous captures and unsaved memory reads; failed proofs retain explicit held diagnostics. Retain exact emitted phi-local barriers and bounded dependency traversal.
- Add `reference-snapshots` CI coverage for idempotent captures, mutable owner/index changes, actual CLR null/bounds effect ordering, dominated versus independent cached expressions and rejection without speculative reads. Aggregate field writers also reject these newly tracked captured lanes.
- Deferred array-address semantics and phi planning remain the next integration layer; this prerequisite does not enable unproved array-address rewriting. Previous padding batch `6966dcb` passed complete recovery run [46934184794](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46934184794). Snapshot commit `dd3b19e` passed complete recovery run [46934517032](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46934517032) and Windows release run [46934517022](https://github.com/kudeed/Rewind-IL2CPP/actions/runs/46934517022).

## Integrated candidate

- Content from `origin/experiment/bus-fever-batch20-v10-c1` (`775848d`), including its ancestor branches, adapted to the upstream recovery and source APIs on main.
- Preserve upstream P/Invoke recognition, per-method iterator handling, structured name sanitation and emitted marker types. Do not restore `SourceCleanup` or the old marker-helper replacement.
- Preserve generic value-type flags from PAP commit `5df6b41`.
- Preserve declared generic fixed-buffer extent only when field storage is independent of type arguments (PAP LayoutCalculator change).
- Keep the nullable fixes and escaped-type syntax-node fix on main.

## Second integration candidate

- Cars `2c433cc`: SIMD OR-NOT, zero/absolute floating comparisons, narrowing and widening conversions, vector rounding, interleaved structure loads/stores, and scalar fixed-point conversion. Carry decoder and lifter changes together; retain register snapshots for overlapping operands and wrapped vector lists.
- PAP `5df6b41`: authenticate ELF relative pointers against original RELA records and loaded memory; expose a bounded unwind-range query while retaining the existing 16 KiB default; bound dynamic symbol names by their string table.
- Tighten the imported ELF file-range check to avoid signed addition overflow on malformed segment sizes.
- Port synthetic ARM64 lane/full-state fixtures and ELF relative-pointer rejection fixtures. Require explicit FPCR evidence in both ARM64 fixture formats.
- Keep main's public-key loading, existing recovery APIs and .NET 10 target. Branch snapshots containing older versions of these files are not replacements for main.
- Checkpoint `08c3b5c` adds historical snapshots only, with no active source changes. Its .NET 9 variant is not selected. Its unvalidated method-class initialization experiment remains deferred alongside the PAP initialization review.

## Copy matcher integration candidate

- PAP: separate body-descriptor and class-key hashes, resetting descriptor state even after rejection. A malformed body must not affect a neighboring function or a later refinement round.
- PAP: retain absolute ADRP page identity unless the next instruction completely consumes and overwrites that register. Cross-block and escaping page values must not equate different globals.
- Port CopyMatcher hash-isolation and ARM64 page-identity fixtures into CI using source project references. Sparse-reference alias expansion remains pending its independent proof review.

## Exception recovery integration candidate

- Cars: capture leading volatile-to-saved register copies before the artificial try gate; reject backedges, memory operations and saved-register sources. Keep main's late try-start splitting and actual-edge gate insertion.
- Cars: move only explicitly unprotected native prefixes through nested gates, inner first, preserving call/store order and requiring unambiguous LSDA coverage. Invalid or cyclic region ancestry now raises a diagnostic instead of producing a bounded but invalid depth.
- Cars: fold null comparisons only for loads from a caught-exception wrapper, including seeded identity phis. Arbitrary pointers and nullable merges retain their original comparisons.
- CI fixtures cover prefix movement, nested ordering, protected/missing/overlapping LSDA ranges, invalid ancestry, entry-register proof boundaries and caught-exception facts. Landing-pad constant restoration is integrated below; broader floating-state reconstruction remains outstanding.

## Struct field owner integration candidate

- Cars `eaab2d7`: spill struct-valued expressions once before field-address access. Preserve main's numeric-reference diagnostics, byref behavior and pointer handling.
- Adapt the managed-only struct owner fixture to main's two-argument Owner method. CI checks generated IL, call evaluation order, generic/nested struct returns, writeback, exception behavior and rejection of untyped addresses.

## Landing constant integration candidate

- Cars: solve saved-register constants over normal edges and original throwing-call edges before discarding alternate landing prefixes. Restore only common constants whose preceding prefix cannot observe or overwrite them.
- Keep unknown instructions, ambiguous catch coverage, conflicting paths and unseeded values outside the proof. Clear restored state between lifts, and apply the known catch selector after lost-register markers.
- Add RequiredLandingSmoke to CI for throw-site state, alternate setup, conflicting constants, unknown instructions, loops and zero-extension of W-register writes.

## Nested catch protection integration candidate

- Cars: include inner protected calls when planning an enclosing try proven by handler-call LSDA edges. Reject cyclic protection and non-nested region bodies; order equal-sized bodies by protection depth.
- Preserve main's late-start splitting and current-predecessor gate insertion. Do not import the branch's removal of these safeguards or its unused saved-predecessor list.
- Add a direct PlanRegions CI fixture for outer protection of an inner catch, shared-entry gate order, cyclic handler protection and a bypass from unprotected entry code.

## Scalar landing setup integration candidate

- Cars: compare complete linear landing-prefix register expressions rather than an intermediate instruction word. Only matching terminal values dependent on exception, selector or frame inputs qualify; stores, calls, flags, writeback addressing and unknown instructions remain rejected.
- Keep the failure diagnostic when equivalence is not proven, now with register, pad and instruction addresses. Floating-state equivalence is not enabled by this scalar proof.
- Extend RequiredLandingSmoke with the branch's positive and negative scalar setup cases, adapted to main without importing unrelated FsmConstructionSmoke changes.

## Resolved stack guard integration candidate

- Cars: reuse the existing exact TPIDR_EL0 + 0x28 guard rule after stack promotion and before typed HIR rebuilding, when resolved aliases expose the original load.
- Share the address predicate with the initial ARM64 load path and record the late recognition in receiver notes. Other TLS slots, widths and operations remain unchanged.
- Extract the focused stack-guard cases from StackLifetimeSmoke into a self-contained CI fixture; unrelated lifetime and padding experiments remain outside this port.

## Constrained RGCTX model integration candidate

- PAP: retain the original encoded method identity alongside the constrained type. Reuse the existing token decoder; preserve registered generic instances and leave invalid/non-method tokens unresolved.
- Keep main's public-key and storage-name handling. This ports model information only; the broader runtime-constrained-invoker recovery remains outstanding.
- Add synthetic RgctxOf CI coverage for pre/post-v27 token encodings, method definitions, generic instances, invalid/missing tokens, ordinary entries, cache identity and image separation.

## Archived receiver branch disposition

- Compared all four changed files in `250ed55` (`archive/mj0-pretransition-worktree-20261128`) against main. Atomic checked arguments, unused receiver restoration, indirect-result handling, stack-width adaptation and reference casts are already represented by the bus integration. Main also contains the complete archived receiver fixture plus newer direct-transfer tests.
- Keep the current implementations and their newer safety checks; no archived source replacement is needed. Add Arm64ReceiverProofSmoke to CI with warnings as errors.
- Tighten the archived indirect-result entry recognizer: stop at transfers, traps, unknown operations and x8 overwrites; require full-width unshifted pointer copies. Add negative cases for branch boundaries, overwritten x8 and non-copy OR instructions, alongside positive store and independent-write cases. This helper currently has no production callers; ABI-based receiver recovery remains separate.
- Static checks only; execution of the receiver fixture remains pending CI.

## Runtime sizeof integration candidate

- PAP: recover exact ordinary ARM64 uint32 class.stack_slot_size loads as symbolic CLR sizeof for closed types and generic parameters owned by the current method/type. Reject foreign generic parameters, malformed types, indexed/narrow addresses and nonordinary loads; initialization calls and other memory effects remain independent.
- Mark absent stack_slot_size as -1 without changing subsequent layout offsets or main's initialization-exception handle fields.
- Preserve main's earlier SRuntimeSize classification for fully shared bodies, whose stack/memcpy consumers depend on that semantic value. Array element-size and PAP generic-memory recovery are outside this port; omit their unused size cache.
- Adapt RuntimeSizeOf.Tests to source project references and remove its frozen-binary layout substitution. CI covers emitted CLR behavior, owned generic instantiations, layout/address/native-load rejection and the fully shared semantic boundary. Not executed locally.

## Runtime array element-size integration candidate

- PAP: retain symbolic sizeof(element) for exact SZ-array class descriptors, including owned generic element types. For an array instance, require ordinary ARM64 class and element-size loads, the same array identity and an explicit dominating non-null edge.
- Keep main's fully shared SRuntimeSize path first. Do not infer an exact runtime element class from a covariant static array type; only its element storage size is interpreted here.
- Port the metadata pointer-load/address predicates needed by this path. Reject unknown/acquire/writeback loads and malformed addresses. Length-based null proofs, dynamic array indexing, element-class tests and the unused owner cache remain deferred with their dependent recovery paths.
- Extend the existing CI sizeof fixture with emitted fixed/generic array-element sizes, both null-comparison polarities, reversed operands, reference elements, missing/wrong guards, bypass paths and invalid class reads. Tests remain unexecuted locally.

## Grounded metadata phi integration candidate

- Adapt PAP's grounded phi-component algorithm to main's MetadataPhiJoin instead of replacing the metadata recovery API. Cyclic phis qualify only when every component reaches a known non-phi source and all sources identify the same class, method or RGCTX context.
- Preserve main's strict metadata identity rules and bounded projection recursion. Reject dead sources, detached phis, malformed predecessor counts, conflicting sources and ungrounded cycles; traverse phi chains iteratively within the existing work budget.
- Extend MetadataPhiJoinSmoke with grounded/ungrounded cycles and dead/detached inputs, and add it to CI with warnings as errors. Broader PAP metadata kinds, depth-width handling and projection changes remain outstanding.

## Metadata projection integration candidate

- Adapt PAP's ordinary ARM64 pointer-load and bounded address proofs to main's existing metadata projection. Validate native loads before accepting cached meanings; reject acquire, non-temporal, writeback, partial, dead and missing-address reads. Nested full-width constant addresses are accepted only without overflow or multiple bases.
- Require the declaring class and method generic argument counts to match before projecting MethodInfo/class RGCTX members. Keep main's supported metadata kinds and own-parameter behavior; broader PAP type/depth/method-code merges remain deferred.
- Move the shared metadata-read predicates out of the array-specific file. Existing non-ARM64 metadata handling keeps its architecture support.
- Adapt MetadataMerges.Tests to project references and main's supported identity set. CI includes emitted generic sizeof through a MethodInfo class diamond, guarded native-load/address boundaries, malformed generic instances and grounded phi cycles. Compilation and execution remain pending CI.

## Additional metadata identity integration candidate

- PAP: retain type descriptors, field descriptors and method-code identities across exact branch joins using main's MetadataPhiJoin. Keep method records distinct from code pointers and preserve generic arguments; reject fields whose explicit declaring type names another owner.
- Project ordinary MethodInfo.methodPointer and, for v29+, virtualMethodPointer loads to the existing SMethodCode semantic. The invoker slot is not a method code pointer.
- Extend both CI metadata fixtures with identity/mismatch checks and native code-pointer projection through DeclarePhis. Broader constrained and runtime object/type-depth merges remain outstanding. Tests are pending CI.

## Constrained RGCTX semantic integration candidate

- PAP: carry the original constrained method identity from the already-integrated model into SConstrained, substituting both class and method arguments through the RGCTX context. Share target inflation with ordinary method entries.
- Keep main's existing constrained-call consumer and fully shared runtime semantics. The broader PAP runtime constrained-invoker protocol still requires separate adaptation.
- Permit constrained descriptor joins only with a known, matching target and constraint type. A missing target remains unresolved and cannot prove a merge.
- Extend CI metadata fixtures with substituted target retention, unchanged ordinary-method inflation and constrained identity mismatch/missing-target cases. Not compiled or executed locally.

## ARM64 switch integration candidate

- Cars: prove a hoisted table-base register on all original control-flow paths, then repeat the proof with the table targets/backedges included. Unknown entry roots, conflicting writes and unmodeled indirect edges reject the proof; nonlocal tables must be mapped read-only data.
- Follow exact W-register copies and low-32-bit AND masks back to the checked index. Preserve the table-load address in A64Block and snapshot the index at that load before later register overwrites.
- Keep main's returning-load-island and exception handling behavior. The Cars loop-bound recognizer is not enabled: its textual checks still need a control-flow proof that paths cannot revisit the induction increment while bypassing its bound check.
- Port RequiredMaskedSwitchIndexSmoke and extend it with an actual lifted switch whose index register is overwritten, plus table-base fixed-point tests for unknown roots and clobbering backedges. CI execution is pending.

## Bottom-tested switch loop integration candidate

- Port Cars' bounded loop-shape recognizer and close the bound proof over the actual table targets before accepting a switch. Track whether the induction value is uninitialized, below the bound, incremented, or compared on every reachable instruction path.
- Only the matching comparison/backedge can re-establish the bounded range after incrementing. Reject case targets that skip the increment/comparison, exhausted paths that re-enter the increment and additional roots lacking initialization evidence.
- Extend the ARM64 switch CI fixture with a complete two-case induction loop and five negative mutations. This supersedes the earlier deferral of the textual-only loop recognizer; no local .NET execution was performed.

## Native call continuation integration candidate

- Cars: before exception-region planning, split two-way guard blocks immediately after direct calls explicitly marked unprotected by one unambiguous LSDA entry. Preserve instruction order, call addresses and the original conditional targets.
- Keep protected/ambiguous/absent entries, indirect calls, noncontiguous instructions and switch-index blocks unchanged. Main's outline and late try-start handling remain intact.
- Add a self-contained CI fixture for single/multiple splits, unchanged instruction sequences, fallthrough edges, idempotence and ten rejected boundary shapes. Not executed locally.

## Native frame access shape integration candidate

- Cars dependency for landing-float recovery: annotate closed ABI call shapes with pointee extents and conservative result-address retention. Unknown raw-pointer extents remain -1; incomplete/disagreeing ABI layouts remain unknown.
- Combine footprints across matching call candidates without narrowing possible accesses. Preserve main's ARM64 clobber proofs and physical result counts when copying shapes; attach copy/fill/reference-barrier contracts only to identified helpers.
- Add shape/union boundary cases to the existing CI fixture. Landing-float borrowers and prefix equivalence are connected in the following candidate; compilation and execution are pending CI.

## Floating landing setup integration candidate

- Cars: compare a primary scalar frame reload with an alternate saved-FP-register copy using every original throwing predecessor. Require the same private frame cell, a closed non-address-returning call, no overlapping outgoing arguments/stores, and unchanged SP between load and call.
- Carry frame-address origins through the original CFG and exceptional edges. Prove borrowed argument use through bounded native callee inspection; reject escaping pointers and observable private pointer parks. Retain main's late try-start and live gate predecessor logic.
- Adapt the source proof to reject unmodelled atomic/system effects explicitly: store-release reads its data from Rt, which a generic scalar operand check would miss. Check old BFM destinations as well as actual scalar sources. Reset diagnostic deduplication for each lift.
- Add a self-contained CI fixture for saved/copy-chain prefixes, conflicting original predecessors, unknown call contracts, aliasing stores, changed SP, outgoing/incoming cells and bounded/escaping native borrowers. Compilation and execution remain pending CI.

## Scalar and floating receiver integration candidate

- Cars: extend receiver independence across decoded scalar FP arithmetic/comparisons, FP absolute difference, conditional GP selection and multiply-add. Numeric SIMD register indices never count as a read or overwrite of GP x0; real GP sources and accumulators remain checked.
- Accept an unchanged x0 at the root's ordinary return only when the exact unique nongeneric method has a known FP/HFA return ABI. Nested native callees still have to overwrite incoming x0 before any use or return. Preserve main's direct-transfer, indirect-result-buffer and returning-load-island proofs.
- Extend the existing CI receiver fixture with arithmetic/source boundaries, FP versus integer returns, receiver stores/transfers and transitive root/child separation. Broader Cars exceptional-entry and backward-edge receiver rules remain outstanding; no local .NET execution.

## Runtime field metadata integration candidate

- PAP: retain the class field-table offset and FieldInfo stride without changing main's initialization-exception handle layout. Recover the first field and constant record indexing in metadata definition order, preserving instantiated owner arguments.
- Reject out-of-range/misaligned offsets, mismatched declaring types, incomplete generic instantiations, non-pointer/dead arithmetic and overflow. ARM64 table loads additionally require main's ordinary full-width metadata-read proof; acquire/partial accesses keep their original handling.
- Add layout, generic-owner, descriptor-index and native read boundary cases to the existing metadata CI fixture. Field-buffer writers and dynamic generic frame consumers remain outstanding until their memory contracts are integrated. No local .NET execution.

## Named ARM64 defaults integration candidate

- PAP: discover exact exported class-from-name calls using proved corlib-image identity, immutable namespace/name strings and bounded settled CFG facts. Retain identities parked in preserved registers and paired global stores; unknown predecessors/calls invalidate volatile facts.
- Adapt the branch's veneer exclusion to main's original-address CFG: reject out-of-range blocks for this proof. Preserve the existing locator, but include its results in conflict checks and report contradictory slot identities explicitly instead of overwriting them. Bound identifiers to their immutable section.
- Add a CI fixture for exact/wrong lookup targets and image identities, preserved/volatile registers, paired/partial/writeback stores, slot bounds, identifier boundaries and address overflow. Full ELF unwind/CFG discovery and compilation remain pending CI; no local .NET execution.

## Generic body provenance integration candidate

- PAP: open generic recovery templates retain the exact registered MethodInst supplying their native body. Thread this provenance through recovery/rebuilds to main's ABI adapter, so another registration at the same address cannot select its ABI.
- Validate explicit registration identity, address, method, generic arity and absence of nested/cyclic body references. Invalid explicit provenance reports an error instead of searching for a replacement. Select full-sharing placeholders by the two exact official type names, not a name prefix.
- Add the existing fully shared ABI fixture to CI and extend it with same-address ordinary/shared selection and invalid provenance cases. This retains main's currently supported runtime/return-buffer conventions; PAP's broader direct-T, aggregate, stack-argument and generic-memory ABI consumers still require integration. No local .NET execution.

## Static runtime field address integration candidate

- PAP: identify the complete five-instruction ARM64 FieldInfo parent/offset/static-fields leaf and named static-field-address helper. Keep main's helper kinds and metadata caller contracts; attach exact physical register clobbers to shape-proved leaves.
- Recover ordinary and tail address results only from a typed static field descriptor with matching, nameable owner/field type and complete generic arguments. Literal, thread-static, instance and negative-offset fields remain unsupported by this contract; buffer-write overloads are still separate outstanding work.
- Extend metadata CI coverage with exact/commuted leaf shapes, altered offsets, register overlap, zero extension, shifts, acquire/store instructions, return/bounds checks and inflated static-field location boundaries. No local .NET execution.

## Binary scaling helper integration candidate

- PAP: classify ldexpf with one floating value, one integer exponent and a float result. Preserve main's other math helper mappings and assign the independent ARM64 argument banks correctly.
- Lower binary32 scaling through one evaluation of each input, an exact finite positive binary64 power-of-two factor, and the final binary32 conversion. Use this representation consistently without depending on a target MathF.ScaleB member. Reject missing/incompatible helper inputs before emitting statements.
- Add actual emitted-IL comparisons with MathF.ScaleB across signed zero, subnormals, finite endpoints, infinities, NaN and extreme exponents, plus ABI/contract checks. Compilation and execution remain pending CI; no local .NET execution.

## Outstanding

- Remaining Cars recovery: overlapping native receiver proofs, exception-region and native-memory recovery APIs still need adaptation. The mixed candidate was not committed.
- Remaining PAP recovery: ABI, metadata, native control flow and output changes still need review and integration.
- Archive/checkpoint-only variants: compare to their later replacements; do not restore obsolete source rewriting or environment-specific state.

## Validation

- Completed: patch whitespace checks, conflict marker scan, project-reference file existence checks, Python oracle syntax checks and workflow YAML structure checks. Pinned oracle dependency versions were checked against PyPI.
- Not run locally: .NET compilation or regression suites, per user instruction.
- Added `recovery-checks.yml` for CLI compilation with warnings as errors and DoubleBitCastSmoke, Arm64CompareExchangeShapeSmoke, VirtualDelegateDupSmoke. Also added CPU-oracle comparison for Arm64LaneSmoke and RequiredSimdSmoke, plus Rewind.Core.RelativePointers.Tests, Rewind.Analysis.CopyMatcher.Tests, RequiredNativeTryPrefixSmoke and RequiredCaughtExceptionSmoke. This remains a regression subset, not full corpus coverage.

## Remote branch inventory

| Branch | Status |
| --- | --- |
| `origin/archive/mj0-pretransition-worktree-20261128` | Content accounted for through bus integration; receiver fixture pending CI |
| `origin/checkpoint/20261130-historical-generic-source` | Outstanding; selected adaptations noted above |
| `origin/experiment/batch-double-bitcast-v155` | Included through first candidate; pending CI |
| `origin/experiment/batch-guarded-receiver-v165` | Included through first candidate; pending CI |
| `origin/experiment/batch-inline-receiver-v162` | Included through first candidate; pending CI |
| `origin/experiment/batch-list-append-v147` | Included through first candidate; pending CI |
| `origin/experiment/batch-list-append-v151` | Included through first candidate; pending CI |
| `origin/experiment/batch-list-branches-v159` | Included through first candidate; pending CI |
| `origin/experiment/batch-list-clear-v158` | Included through first candidate; pending CI |
| `origin/experiment/batch-list-schedule-v157` | Included through first candidate; pending CI |
| `origin/experiment/batch-packed-float-v154` | Included through first candidate; pending CI |
| `origin/experiment/batch-proven-receiver-v160` | Included through first candidate; pending CI |
| `origin/experiment/batch-virtual-delegate-v161` | Included through first candidate; pending CI |
| `origin/experiment/batch-wider-getter-v156` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch01` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch02` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch03` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch04` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch05` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch06` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch07` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch08` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch09` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch10` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch11` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch12` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch13` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch14` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch15` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch16-v10` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch17-v10` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch18-v10` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch19-v10` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch19-v10-c1` | Included through first candidate; pending CI |
| `origin/experiment/bus-fever-batch20-v10-c1` | Included through first candidate; pending CI |
| `origin/experiment/cars-recovery-20261128` | Outstanding; selected adaptations noted above |
| `origin/experiment/cars-recovery-20261130` | Outstanding; selected adaptations noted above |
| `origin/experiment/diagnostics-warning-v153` | Included through first candidate; pending CI |
| `origin/experiment/first5-tested-snapshot-v141` | Included through first candidate; pending CI |
| `origin/experiment/list-array-schedule-v171` | Included through first candidate; pending CI |
| `origin/experiment/mj0-bus-seed-20261128` | Included through first candidate; pending CI |
| `origin/experiment/native-guards-selected-fields-v170` | Included through first candidate; pending CI |
| `origin/experiment/nested-list-owner-v172` | Included through first candidate; pending CI |
| `origin/experiment/recovery-evidence-v07` | Included through first candidate; pending CI |
| `origin/fix/pap-v10-batch-recovery-20261129` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v8-batch-recovery-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-arm64-numeric-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-arm64-simd-memory-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-branch-veneers-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-cleanup-and-call-receivers-20261129` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-closure-receivers-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-derived-virtual-dispatch-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-exception-factories-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-r24-conservative-recovery-20261129` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-r26-batch-recovery-20261129` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-sincos-output-effects-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/pap-v9-typed-wide-stores-20261128` | Outstanding; selected adaptations noted above |
| `origin/fix/v11-rgctx-polarity-20261201` | Outstanding; selected adaptations noted above |

### Selected managed reference windows

Adapted PAP's `SelectedReferenceWindows` bridge to main's `ResolveMemoryPlace`
entry point. An exact constant-offset select over adjacent scalar fields can retain
one ordinary eight-byte read through a managed byref. Complete inline layouts,
unique SSA consumers, native instruction shape, dominance, capture ownership and
argument history are checked before constructing the view. Unknown HIR operations
remain rejected; main's opaque indirect-call representation is covered explicitly.

Ported the branch fixture with its independent byte-read oracle, actual CLR emission,
saved-condition cases and rejection boundaries. The normal CI invocation always
executes all cases; optional branch journal/report arguments remain available.
The fixture uses main's shared CLR dependency binding. Added it to Recovery checks;
local .NET execution remains disabled at the user's request.

### Managed field and frame reference merges

Adapted PAP's early managed-field address-phi planning and final managed-reference
merge proof together. Exact static field identities anchor reference-field merges;
ordinary native loads, matching incoming field types and immediate dereference
ordering are required. Main additionally checks live grounded inputs, reachable
reciprocal CFG edges and native memory-operation boundaries.

The final proof retains CIL byref locals only when every target, use and definite
assignment is established. Unknown HIR, unreachable blocks, ambiguous terminators,
escaped locals and reads before assignment are rejected. Main's existing recovery
path remains for unproved cases. MetadataMerges now exercises field identity and
frame selection through production CLR emission as well as negative proof cases.

### Captured reference truth

Adapted PAP's truth-only reference OR recovery alongside main's existing direct
joint-null comparison. The native OR may become eager Boolean OR only if every
live use is an exact pointer-width comparison with zero. Main independently scans
actual consumers to reject stale use-table evidence and numeric uses. Operands
must already be reference locals or arguments, never newly reread fields.

Direct comparison now respects a captured OR definition instead of reconstructing
its original operands. MetadataMerges exercises both comparison polarities and
operand orders through production CLR emission, mutating both arguments after
capture. Negative cases cover numeric and hidden consumers, dead inputs/users,
nonzero/partial-width tests, pointers and field expressions.

### Complete-body unused stack argument proof

Integrated PAP's raw-body receiver-proof foundation and unused stack-argument
recovery, including the branch's canonical private-stack-placeholder fixture.
Only missing/undefined or canonical unbound private stack entries are candidates;
real captured values, contexts, byrefs and aggregates are preserved. The complete
callee must neither touch the formal's bytes nor expose an entry-SP-derived address.
Return control, native extent and exception boundaries are checked before this proof.

Main additionally requires the original caller instruction to be the exact direct
ARM64 transfer and records the successful proof in HIR notes. Unexpected proof
exceptions propagate with the callee address, offset and width instead of silently
becoming a negative cached result. The fixture is now part of Recovery checks and
adds rejection cases for mismatched native call instructions/targets. Receiver
substitution and its EH/phi dependencies are still outstanding.

### Runtime reference factory postconditions

Adapted PAP's complete native Type-to-object factory proof and call-result refinement.
The original factory call remains in the HIR; only its normally returned reference
receives a cast to the known GetType subject. The proof requires exact core-library
identities, supported ABI, an exact LSDA-free ELF range, a complete raw lift, allowed
Type queries and preservation of the incoming runtime Type on every returning path.
Main's fully-shared flags and dominating type-fact APIs are used. Unexpected proof
exceptions propagate with the method/address instead of silently caching failure.

Added a synthetic ELF fixture with actual unwind records and ARM64 tail code,
negative type/source/target/ABI cases, and a call-postcondition test that retains the
original HCall. Added the suite to Recovery checks. Broader unused receiver recovery
remains separate and outstanding.
