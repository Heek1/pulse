import type { Metadata } from "next";
import Link from "next/link";
import { Logo } from "@/components/brand/Logo";
import styles from "@/components/landing/Landing.module.css";
import { LiveModels } from "@/components/landing/LiveModels";
import { LiveMonitor } from "@/components/landing/LiveMonitor";
import { LiveTrace } from "@/components/landing/LiveTrace";
import { ButtonLink } from "@/components/ui/Button";
import { CodeBlock } from "@/components/ui/Copy";
import { parseQuestion } from "@/lib/ask/parse";
import { askToParams } from "@/lib/ask/query";
import { REPOSITORY_URL } from "@/lib/demo/mode";

export const metadata: Metadata = {
  alternates: { canonical: "https://heek1.github.io/pulse/" },
};

const DEMO_HREF = "/projects/demo/traces";
const DOCS_HREF = "/docs/";

/** A question for Ask Pulse, read at build time into the query the Ask page runs. */
const QUESTION = "slowest Gemini calls from yesterday that failed";
const ASK_HREF = `/projects/demo/ask?${askToParams(parseQuestion(QUESTION).query, QUESTION).toString()}`;

const INSTRUMENT = `import pulse
from openai import OpenAI

pulse.init(api_key="pk_...")
client = pulse.wrap(OpenAI())`;

const RUN = `git clone ${REPOSITORY_URL}.git && cd pulse
docker compose up -d --build`;

const SECURITY = [
  {
    title: "Keys stored as Argon2id hashes",
    text: "Pulse keeps only a key's prefix and an Argon2id hash. A key is shown once and can be revoked at any time.",
  },
  {
    title: "Projects kept apart",
    text: "The server works out which project a request may read from the key or your membership, never from the request alone. A test suite tries to cross that line on every change.",
  },
  {
    title: "Limits on everything that comes in",
    text: "Strict schemas, batches of at most 1 MB and 500 spans, and rate limits per key and per address.",
  },
  {
    title: "A locked-down dashboard",
    text: "A Content-Security-Policy with a new nonce for every page, session cookies that scripts cannot read, and CSRF checks on every change.",
  },
  {
    title: "Checked on every pull request",
    text: "CodeQL, gitleaks and dependency review run on every change. Actions and dependencies are pinned, and Dependabot keeps them current.",
  },
  {
    title: "Small images that run as no one",
    text: "Distroless containers that run as an unprivileged user, built from base images pinned by digest.",
  },
];

const NEXT = [
  {
    title: "Privacy Shield view",
    text: "What the SDK masked in each project, by type and over time, without ever showing a masked value.",
  },
  {
    title: "Budget guard",
    text: "A forecast of the month's spend, and an SDK that warns, switches to a cheaper model or stops when a budget runs out.",
  },
  {
    title: "Alerts",
    text: "Error rate, latency and spend checked against your limits, sent as signed webhooks that cannot reach your internal network.",
  },
  {
    title: "Audit chain",
    text: "Every administrative action in a hash-chained log, so changing the history shows.",
  },
];

/** The demo's front page (heek1.github.io/pulse): what Pulse is, shown with the live demo's own components. */
export default function LandingPage() {
  return (
    <>
      <a className="skip-link" href="#main">
        Skip to content
      </a>
      <header className={styles.top}>
        <Link href="/" className={styles.brand} aria-label="Pulse home">
          <Logo compact />
        </Link>
        <nav className={styles.nav} aria-label="Pulse">
          <Link href={DOCS_HREF}>Docs</Link>
          <Link href={DEMO_HREF}>Live demo</Link>
          <a href={REPOSITORY_URL}>GitHub</a>
        </nav>
      </header>

      <main id="main" className={styles.page}>
        <section className={styles.hero} aria-labelledby="hero-title">
          <h1 id="hero-title" className={styles.title}>
            Open-source observability for LLM applications.
          </h1>
          <p className={styles.lead}>
            Pulse records every step your agents take, from each model call to each tool and search, with what it cost
            and how long it took. Personal data is masked inside your app before anything is sent. You run it yourself,
            with one command.
          </p>
          <div className={styles.actions}>
            <ButtonLink variant="primary" href={DEMO_HREF}>
              Open the live demo
            </ButtonLink>
            <ButtonLink href={REPOSITORY_URL}>Source on GitHub</ButtonLink>
          </div>

          <figure className={styles.monitor}>
            <LiveMonitor />
            <figcaption className={styles.caption}>
              This is the demo, running in your browser: a simulated support assistant answering tickets. Each beat is
              five seconds of requests, amber when slow and red when one failed. Click a beat to open its trace.
            </figcaption>
          </figure>
        </section>

        <section className={styles.section} aria-labelledby="steps-title">
          <div className={styles.intro}>
            <h2 id="steps-title" className={styles.heading}>
              Every step of a request, in the order it ran
            </h2>
            <div className={styles.copy}>
              <p>
                A trace shows one request the way your code handled it: the plan, the searches, the tool calls and every
                model call, nested where they ran. Retries and failures stay where they happened, so a slow answer points
                at the step that made it slow.
              </p>
              <p>
                The SDK records model calls for you; any other step is one <code>with pulse.span(...)</code> block.
              </p>
              <p>
                To find a request, ask in plain words, such as{" "}
                <Link href={ASK_HREF}>&ldquo;{QUESTION}&rdquo;</Link>. The question is read by rules in your browser and
                never sent to a model.
              </p>
            </div>
          </div>
          <LiveTrace />
        </section>

        <section className={styles.section} aria-labelledby="models-title">
          <div className={styles.intro}>
            <h2 id="models-title" className={styles.heading}>
              What each model costs, and how fast it answers
            </h2>
            <div className={styles.copy}>
              <p>
                Spend, calls, errors and latency for every model your app uses, from the last hour to the last 30 days.
                Costs are worked out from token counts at each provider&apos;s list price.
              </p>
              <p>This is the demo&apos;s last 24 hours, across six models from three providers.</p>
              <p>
                To see what the same calls would cost on another model, open the{" "}
                <Link href="/projects/demo/models/swap">model swap simulator</Link>.
              </p>
            </div>
          </div>
          <LiveModels />
        </section>

        <section className={styles.section} aria-labelledby="privacy-title">
          <div className={styles.intro}>
            <h2 id="privacy-title" className={styles.heading}>
              Personal data stays in your app
            </h2>
            <div className={styles.copy}>
              <p>
                The SDK masks e-mail addresses, phone numbers, card numbers, IBANs, API keys and JWTs in your own process,
                before a trace is sent. The same value always gets the same placeholder, so you can still follow one
                customer through a conversation.
              </p>
              <p>
                Names in free text are not detected. Add your own patterns or a <code>redact</code> hook for those, or turn
                content capture off.
              </p>
            </div>
          </div>
          <div className={styles.privacy}>
            <figure className={styles.sample}>
              <figcaption className={styles.sampleLabel}>What your app sends to the model</figcaption>
              <p className={styles.sampleText}>
                Hi, this is Jane Doe. Please refund order 1182 to card <mark className={styles.found}>4242 4242 4242 4242</mark>{" "}
                and confirm to <mark className={styles.found}>jane.doe@example.com</mark> or{" "}
                <mark className={styles.found}>+1 202 555 0143</mark>.
              </p>
            </figure>
            <figure className={styles.sample}>
              <figcaption className={styles.sampleLabel}>What Pulse receives</figcaption>
              <p className={styles.sampleText}>
                Hi, this is Jane Doe. Please refund order 1182 to card <mark className={styles.masked}>&lt;card:ffccijkmpd&gt;</mark>{" "}
                and confirm to <mark className={styles.masked}>&lt;email:onjkeoikol&gt;</mark> or{" "}
                <mark className={styles.masked}>&lt;phone:pcpcoccmao&gt;</mark>.
              </p>
              <p className={styles.counts}>
                The span also counts what was masked: <code>pulse.privacy.card</code>, <code>pulse.privacy.email</code> and{" "}
                <code>pulse.privacy.phone</code>, one each.
              </p>
            </figure>
          </div>
        </section>

        <section className={styles.section} aria-labelledby="start-title">
          <div className={styles.intro}>
            <h2 id="start-title" className={styles.heading}>
              Two lines in your app, one command to run
            </h2>
            <div className={styles.copy}>
              <p>
                Wrap your OpenAI, Anthropic or Google client and every call becomes a span. If Pulse is down or not
                configured, your app carries on as before.
              </p>
              <p>
                Pulse runs on Docker: an API, a worker, Postgres, Redis and this dashboard, at{" "}
                <code>localhost:3000</code>. The{" "}
                <a href={`${REPOSITORY_URL}#quick-start`}>quick start</a> covers keys and signing in.
              </p>
            </div>
          </div>
          <div className={styles.start}>
            <CodeBlock label="Python" code={INSTRUMENT} />
            <CodeBlock label="Terminal" code={RUN} />
          </div>
        </section>

        <section className={styles.section} aria-labelledby="security-title">
          <div className={styles.intro}>
            <h2 id="security-title" className={styles.heading}>
              Built to hold other people&apos;s data
            </h2>
            <div className={styles.copy}>
              <p>
                Prompts carry customers&apos; words, so Pulse is built like it holds them. The{" "}
                <Link href={`${DOCS_HREF}security/`}>security policy</Link> and the{" "}
                <Link href={`${DOCS_HREF}threat-model/`}>threat model</Link> have the details.
              </p>
            </div>
          </div>
          <dl className={styles.facts}>
            {SECURITY.map((fact) => (
              <div key={fact.title} className={styles.fact}>
                <dt>{fact.title}</dt>
                <dd>{fact.text}</dd>
              </div>
            ))}
          </dl>
        </section>

        <section className={styles.section} aria-labelledby="next-title">
          <div className={styles.intro}>
            <h2 id="next-title" className={styles.heading}>
              Coming next
            </h2>
            <div className={styles.copy}>
              <p>
                Pulse is built in the open, one milestone at a time. These are being built now; follow them in the{" "}
                <a href={`${REPOSITORY_URL}/pulls`}>pull requests</a>.
              </p>
            </div>
          </div>
          <dl className={`${styles.facts} ${styles.planned}`}>
            {NEXT.map((item) => (
              <div key={item.title} className={styles.fact}>
                <dt>{item.title}</dt>
                <dd>{item.text}</dd>
              </div>
            ))}
          </dl>
        </section>
      </main>

      <footer className={styles.footer}>
        <p>
          Pulse is open source under the MIT licence. Built by Vladyslav Yuzevych.
        </p>
        <p className={styles.footerLinks}>
          <Link href={DOCS_HREF}>Docs</Link>
          <a href={REPOSITORY_URL}>Source on GitHub</a>
          <a href={`${REPOSITORY_URL}/blob/main/SECURITY.md`}>Report a vulnerability</a>
        </p>
      </footer>
    </>
  );
}
