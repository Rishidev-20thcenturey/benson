import Darwin
import Foundation
import JarvisCore

@main
struct JarvisEntry {
    static func main() {
        if CommandLine.arguments.contains("--mcp") {
            JarvisMCPServer.runStdio()
            exit(0)
        }
        // Headless voice regression report (no mic, no network): see VoiceRegressionHarness.
        if CommandLine.arguments.contains("--voice-regression") {
            exit(VoiceRegressionHarness.runCommandLine(arguments: CommandLine.arguments))
        }
        JarvisApp.main()
    }
}
