import Link from "next/link";
import { CodeBlock } from "@/components/ui/Copy";

/** The two lines that send a project its first trace. */
export function firstTraceSnippet(apiKey?: string): string {
  return `import pulse\npulse.init(api_key="${apiKey ?? "pk_..."}")`;
}

/** How to send a first trace from Python, with the key when it is known. */
export function FirstTrace({ apiKey, settingsHref }: { apiKey?: string; settingsHref?: string }) {
  return (
    <>
      <CodeBlock label="Python" code={firstTraceSnippet(apiKey)} />
      <p>
        Then wrap your model client, <code>client = pulse.wrap(OpenAI())</code>, and every call becomes a trace. Install
        the SDK from a clone of the repository with <code>pip install ./sdk/python</code>.
      </p>
      <p>
        {!apiKey && settingsHref && (
          <>
            Need a key? <Link href={settingsHref}>Create one in the project settings</Link>.{" "}
          </>
        )}
        Pulse on another machine? Pass <code>endpoint=&quot;https://…&quot;</code> to <code>pulse.init</code> or set{" "}
        <code>PULSE_ENDPOINT</code>.
      </p>
    </>
  );
}
