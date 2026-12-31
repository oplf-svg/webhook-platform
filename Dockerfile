# The API and the worker in one image, the receiver for AWS Lambda, the receiver for Google's Cloud Run, and the arena's healer. What it promises stands in docs/container.md.
#
# Nothing is run while it is built: no shell, no package manager, no network. So the files in it are the very files that the
# tests ran against, and for another kind of processor only the base is another one.
#
# .github/scripts/image.sh builds it. The folder that it sends to Docker holds api/, worker/, lambda/, google/, healer/,
# certificates/ and licenses/, nothing else.

# Microsoft's ASP.NET runtime without a shell. The fingerprint names a list that holds linux/amd64 and linux/arm64.
# global.json names the SDK that came with this version of .NET. The two move together, and so does the day in the next line.
# .NET 10.0.16 was released on 2026-12-08.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb

COPY api/ /app/api/
COPY worker/ /app/worker/
# Never started here: the deploy on AWS takes these files out of the signed image, zips them and gives them to Lambda's own .NET.
COPY lambda/ /app/lambda/
# Started by Cloud Run with "/app/google/Platform.Google.dll" after the entry point. Ours alone: no package comes with it.
COPY google/ /app/google/
# Never started here either: it goes to Lambda as the receiver for AWS does.
COPY healer/ /app/healer/

# The roots of clouds that are in no public list, one file for each: they are not secret. Without them somebody would sooner
# or later switch off the check who the database is. image_look.py knows the fingerprint of each.
COPY certificates/ /app/certificates/

# Our licence, whose it is, and the licence of each package that comes along.
COPY licenses/ /app/licenses/

# Not "/", because the API looks for settings in its working folder and would watch everything below it. And only now: a folder
# that is not there yet is made for the user of the image, who could then put something else into it.
WORKDIR /app

# Settings come from the environment alone, so no file is watched. No other process may look into this one, and with that
# nothing has to be written anywhere. The memory is collected as in the tests.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_hostBuilder__reloadConfigOnChange=false \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0

LABEL org.opencontainers.image.source="https://github.com/oplf-svg/webhook-platform" \
      org.opencontainers.image.title="webhook-platform" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.description="Takes signed webhooks and handles each one exactly once. The company is made up. The licence is that of its own files."

EXPOSE 8080
USER 1654:1654
STOPSIGNAL SIGTERM

# No HEALTHCHECK: the platforms ask over HTTP, and nothing in here could ask.
ENTRYPOINT ["/usr/bin/dotnet"]
CMD ["/app/api/Platform.Api.dll"]
