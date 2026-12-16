import Foundation
import RecordSkillsCore

// Entry point. SkillsApp.main handles the headless modes (--selftest-skills, --check-screen, --process, --picker-shot,
// --smoke) and otherwise runs the menu-bar app. "--skills" is accepted as an optional first argument.
var args = Array(CommandLine.arguments.dropFirst())
if args.first == "--skills" { args.removeFirst() }
SkillsApp.main(args)
