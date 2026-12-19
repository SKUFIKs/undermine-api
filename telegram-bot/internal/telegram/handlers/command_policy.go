package handlers

// manageableBotCommands mirrors the command catalog stored by UnderMineApi. /cancel is a
// system escape command and is intentionally not disableable.
var manageableBotCommands = map[string]struct{}{
	"start":       {},
	"download":    {},
	"servers":     {},
	"profile":     {},
	"settings":    {},
	"support":     {},
	"unlink":      {},
	"help":        {},
	"admin":       {},
	"user":        {},
	"reports":     {},
	"chat":        {},
	"maintenance": {},
	"apply":       {},
	"survey":      {},
}

// IsManageableCommand reports whether key is a bot command whose access can be configured
// per role in the admin panel.
func IsManageableCommand(key string) bool {
	_, ok := manageableBotCommands[key]
	return ok
}
