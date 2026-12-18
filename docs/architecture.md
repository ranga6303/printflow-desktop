# Architecture and job lifecycle

Domain contains immutable records and interfaces. Application references
Domain and owns policy and use cases without Windows calls. Infrastructure
implements the interfaces for Windows printing, profiles, HTTP and PDF
processing. Desktop composes the services with CommunityToolkit.Mvvm.

## Three records per file

StudentRequest preserves the original choices. OperatorOverrides contains
explicit edits only. Null inherits. EffectiveConfig is a validated snapshot
for one queue. Resolve from lowest to highest precedence.

1. Cached driver defaults from the current user's print ticket
2. Sparse QueueProfile in LocalAppData/PrintFlow/profiles
3. StudentRequest
4. OperatorOverrides
5. Capability validation and native ticket verification before dispatch

The profile file name hashes the queue name for path safety. Profiles contain
no binary DEVMODE or PDF content. Saving replaces previous sparse values.
Review range and copy overrides before saving. Switching printers revalidates
the draft. Unsupported requests require operator intervention.

XML names are expanded to namespace URI and local ID. Grayscale and
Monochrome normalize to Bw while keeping their native tokens. Any active
constraint excludes the option. IndianLegal is 215000 × 345000 µm.
NorthAmericaLegal is 215900 × 355600 µm. Other custom stock needs an
explicit shop mapping and rate.

## Printer cache

After the first WPF render, up to four background workers read installed
queues in parallel. Each snapshot holds the capabilities XML, parsed native
options, driver identity, per-user defaults and local calibration. The
counter, recovery flow and student API share those snapshots. Live spooler
status determines availability. Failed refreshes leave an existing entry
stale and unavailable for dispatch. Load drivers refreshes all queues.
Accepting the native settings dialog refreshes only the edited queue.

## Layout and pricing

Page numbers are one-based. ALL and ascending ranges are accepted. Repeated
or invalid pages fail. Sort once and reverse if requested. Auto uses the
first page as a baseline and flips the sheet orientation for two-up.
Portrait duplex defaults to long edge, landscape to short edge. An explicit
binding wins.

Round up selected pages divided by N-up for impressions per copy. For duplex
round up impressions divided by two before multiplying by copies. Ten pages,
two-up duplex, three copies give five impressions and three sheets per copy,
nine sheets total. At ₹2 per sheet a ₹12 quote becomes ₹18. A matching
media-specific rate takes priority over the generic paper rate.

## Confirmation and recovery

On approval, resolve settings and check pricing again. PDFsharp regenerates
the imposed PDF from original bytes with a quarter-inch margin. Actual size
rejects clipping. PDFium rasterizes each face at 300 DPI for the XPS writer.
The driver receives sheet orientation, single-up, disabled equivalent
transformations and copy and collation settings. Ticket substitutions block
dispatch. Validate private driver behavior on each target device.

Each attempt freezes request, overrides, config, printer, price, processed
PDF and confirmation time. The dispatch guard consumes the attempt before
calling Windows. A timeout never triggers automatic replay.

Background workers read PRINTER_INFO_2 and JOB_INFO_2 every 1.5 seconds.
Heartbeats use a monotonic clock and reset on page progress. Waiting jobs
behind the head and intentionally paused jobs do not trigger progress alerts.
Drivers can report zero pages until completion. Disappearance is an unknown
outcome unless confirmed separately. An unavailable queue cannot prove delivery.

Each queue supplies its own XML options. The ticket builder clones the
selected option trees, moves namespace bindings to the ticket root and
omits the capabilities-only constrained attribute. Namespace-qualified
tokens are compared exactly. A missing output color is accepted only when
the loaded driver has a single B&W option and the live merged ticket omits
color. The dispatch worker checks driver identity and runs Windows
MergeAndValidatePrintTicket before writing any pages. An explicit
substitution always blocks submission.

Switching a stopped job to a different queue opens a new draft. Native
settings are resolved against the destination. Paper aliases use local
names or dimensions within 2 mm on each axis. Replacing unavailable stock
requires operator approval. The previous approved price remains visible
until the operator confirms the new price. The original journal entry
remains available until a replacement is confirmed or output is verified.

The counter gates preparation and dispatch separately for each printer.
Before calling Windows, the recovery journal records the frozen decision
and source under a generated attempt ID. Locked sources contain only the
encrypted envelope. Imposed pages are omitted. Restoring a journal entry
cannot dispatch it. New recovery attempts require confirmation and replace
the previous record. Recovery entries are removed on verified completion
or explicit confirmation of order deletion. Form drafts retain their
source and title in the journal. Saved form masters live outside both
incoming orders and the journal.

Mark Done is an operator decision. Reprint Full, Reprint from Page and Move
to Printer create new drafts. Page X refers to an original page in the
approved sequence. Verify physical output and remaining copies before printing.
