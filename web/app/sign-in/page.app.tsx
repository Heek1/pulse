import type { Metadata } from "next";
import { safeReturnUrl } from "@/lib/security";
import { SignIn } from "./SignIn";

export const metadata: Metadata = { title: "Sign in" };

/** What each `?error=` from the API's sign-in means for the person signing in (docs/api/dashboard.md). */
const ERRORS: Record<string, string> = {
  access_denied: "Sign-in was cancelled on GitHub. Try again when you are ready.",
  not_allowed:
    "This GitHub account is not on this Pulse server's list of allowed users. Ask the person who runs it to add your login.",
  github_unavailable: "GitHub did not answer. Wait a moment, then try again.",
  github_profile_invalid: "Pulse could not read your GitHub profile. Try again, or check that your GitHub account is active.",
  sign_in_failed: "Sign-in did not complete, perhaps because it took too long. Try again.",
};

function single(value: string | string[] | undefined): string | undefined {
  return typeof value === "string" ? value : undefined;
}

export default async function SignInPage({ searchParams }: { searchParams: Promise<Record<string, string | string[] | undefined>> }) {
  const params = await searchParams;
  const error = single(params.error);
  return (
    <SignIn
      message={error === undefined ? undefined : (ERRORS[error] ?? ERRORS.sign_in_failed)}
      returnUrl={safeReturnUrl(single(params.returnUrl))}
    />
  );
}
