"use client";

import { useEffect, useRef, useState, type FormEvent } from "react";
import { useApi } from "@/components/providers/ApiProvider";
import { Button } from "@/components/ui/Button";
import { Dialog, DialogActions } from "@/components/ui/Dialog";
import { SelectField } from "@/components/ui/Field";
import { FormStack } from "@/components/ui/Page";
import { Notice } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { TraceExport } from "@/lib/api/types";
import { DEMO } from "@/lib/demo/mode";
import { saveFile } from "@/lib/download";
import { plural } from "@/lib/format";
import { hasNarrowingFilters, RANGES, traceFilterQuery, windowFor, type TraceFilters } from "@/lib/traceFilters";

/** The most traces one file holds, as the API writes it (docs/decisions/0031). */
const EXPORT_LIMIT = 10_000;

/**
 * Downloads the traces the list's range and filters pick as JSON Lines: one
 * trace per line with its spans, oldest first.
 */
export function ExportDialog({
  projectId,
  filters,
  open,
  onClose,
}: {
  projectId: string;
  filters: TraceFilters;
  open: boolean;
  onClose: () => void;
}) {
  const range = RANGES.find((r) => r.value === filters.range)?.label ?? "24 hours";
  const which = hasNarrowingFilters(filters) ? `the traces of the last ${range} that match the filters` : `the traces of the last ${range}`;
  return (
    <Dialog
      open={open}
      onClose={onClose}
      title="Export traces"
      description={
        <p>
          Downloads {which} as JSON Lines: one trace per line with its spans, oldest first, at most {EXPORT_LIMIT.toLocaleString("en-GB")} in a
          file.{" "}
          {DEMO ? "The demo builds the file in your browser." : "Each export is recorded in the organisation’s audit log."}
        </p>
      }
    >
      <ExportForm projectId={projectId} filters={filters} onClose={onClose} />
    </Dialog>
  );
}

function ExportForm({ projectId, filters, onClose }: { projectId: string; filters: TraceFilters; onClose: () => void }) {
  const api = useApi();
  const [content, setContent] = useState<"include" | "omit">("include");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [result, setResult] = useState<TraceExport | null>(null);
  const running = useRef<AbortController | null>(null);

  // Closing the dialog stops a download that is still being read.
  useEffect(() => () => running.current?.abort(), []);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const controller = new AbortController();
    running.current = controller;
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      const query = { ...traceFilterQuery(filters, windowFor(filters.range, Date.now())), content: content === "include" };
      const exported = await api.exportTraces(projectId, query, controller.signal);
      if (exported.traces > 0) {
        saveFile(exported.file, exported.fileName);
      }

      setResult(exported);
    } catch (failure) {
      if (!controller.signal.aborted) {
        setError(failure);
      }
    } finally {
      setBusy(false);
    }
  }

  return (
    <FormStack onSubmit={submit}>
      <SelectField
        label="Prompts and outputs"
        name="content"
        value={content}
        onChange={(event) => setContent(event.target.value as "include" | "omit")}
        hint="Without them the file holds timings, tokens, costs and ratings. Leave them, and users’ comments, out when it goes somewhere that should not see what users wrote."
      >
        <option value="include">Include them</option>
        <option value="omit">Leave them out</option>
      </SelectField>
      {error !== null && <Notice tone="error">{errorMessage(error)}</Notice>}
      {result !== null &&
        (result.traces === 0 ? (
          <Notice>No traces match, so there was nothing to download.</Notice>
        ) : (
          <Notice tone="success">
            Downloaded {plural(result.traces, "trace")} as {result.fileName}.
          </Notice>
        ))}
      {result !== null && !result.complete && (
        <Notice tone="warn">
          The file stops at {EXPORT_LIMIT.toLocaleString("en-GB")} traces. Choose a shorter range or add a filter to export the rest, or continue
          from the cursor on its last line with the API.
        </Notice>
      )}
      <DialogActions>
        <Button onClick={onClose}>{result === null ? "Cancel" : "Close"}</Button>
        <Button type="submit" variant="primary" busy={busy}>
          {result === null ? "Download" : "Download again"}
        </Button>
      </DialogActions>
    </FormStack>
  );
}
