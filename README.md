# Chronicle.Plugin.GoogleBooks

Google Books metadata for [Chronicle](https://github.com/thegoddamnbeckster/Chronicle): book and audiobook descriptions,
covers, ratings, ISBNs, publisher and categories. Powered by Google.

## What you need

Your own Google Books API key: in console.cloud.google.com, APIs & Services, enable the **Books API**, then Credentials,
Create credentials, **API key**. A free key allows about 1,000 requests a day, so a large library fills in over days.

## Install

Install **Google Books** from Chronicle's plugin catalogue, open its settings, paste the key, choose your language, Save and
Test. Then add Google Books to the Books and Audiobooks fields under Settings, Metadata Assignment.

## Good to know

* Google's API terms forbid keeping permanent copies of results beyond their cache header; Chronicle stores what it fetches.
  Google may revoke a key. Use it knowing that.
* Books only: Google has no author or series records.
* A match is taken automatically only when the title is equal and the author matches.

Full notes: [PLUGIN_GOOGLEBOOKS.md](https://github.com/thegoddamnbeckster/Chronicle/blob/main/docs/plugins/PLUGIN_GOOGLEBOOKS.md)
