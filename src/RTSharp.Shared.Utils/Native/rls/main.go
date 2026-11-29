package main

import (
	"encoding/json"
	"os"

	"github.com/autobrr/rls"
)

func list(s []string) []string {
	if s == nil {
		return []string{}
	}
	return s
}

func main() {
	sandbox()

	in := json.NewDecoder(os.Stdin)
	out := json.NewEncoder(os.Stdout)

	var name string
	for in.Decode(&name) == nil {
		r := rls.ParseString(name)

		out.Encode(map[string]any{
			"Type":       r.Type.String(),
			"Artist":     r.Artist,
			"Title":      r.Title,
			"Subtitle":   r.Subtitle,
			"Alt":        r.Alt,
			"Platform":   r.Platform,
			"Arch":       r.Arch,
			"Source":     r.Source,
			"Resolution": r.Resolution,
			"Collection": r.Collection,
			"Year":       r.Year,
			"Month":      r.Month,
			"Day":        r.Day,
			"Series":     r.Series,
			"Episode":    r.Episode,
			"Version":    r.Version,
			"Disc":       r.Disc,
			"Codec":      list(r.Codec),
			"HDR":        list(r.HDR),
			"BitDepth":   r.BitDepth,
			"Audio":      list(r.Audio),
			"Channels":   r.Channels,
			"Other":      list(r.Other),
			"Cut":        list(r.Cut),
			"Edition":    list(r.Edition),
			"Language":   list(r.Language),
			"Size":       r.Size,
			"Region":     r.Region,
			"Container":  r.Container,
			"Genre":      r.Genre,
			"ID":         r.ID,
			"Group":      r.Group,
			"Meta":       list(r.Meta),
			"Site":       r.Site,
			"Sum":        r.Sum,
			"Pass":       r.Pass,
			"Req":        r.Req,
			"Ext":        r.Ext,
		})
	}
}
