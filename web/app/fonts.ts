import { Bricolage_Grotesque, Figtree, JetBrains_Mono } from "next/font/google";

// Fonts are downloaded at build time and served from the dashboard itself.
const display = Bricolage_Grotesque({ subsets: ["latin"], variable: "--font-bricolage", display: "swap" });
const text = Figtree({ subsets: ["latin"], variable: "--font-figtree", display: "swap" });
const mono = JetBrains_Mono({ subsets: ["latin"], variable: "--font-jetbrains", display: "swap" });

/** The class names that define the font variables, for the root `<html>` of both builds. */
export const fontVariables = `${display.variable} ${text.variable} ${mono.variable}`;
