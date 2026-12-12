// Only a successful same-repository PR run for the exact merged file tree can replace a test run.
// No executable artifacts from the PR enter the release. On missing evidence, run the normal suite.
import { execFileSync } from "node:child_process";
import { appendFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

export function priorValidation(api, repo, sha, workflow) {
  const pr = api("commits/" + sha + "/pulls").find(p =>
    p.merged_at && p.merge_commit_sha === sha && p.base.ref === "main" &&
    p.head.repo?.full_name === repo && p.base.repo.full_name === repo);
  if (!pr) return;
  const head = pr.head.sha;
  const { workflow_runs: runs } = api("actions/workflows/" + workflow + "/runs?event=pull_request&head_sha=" + head);
  // Never fall back to an older success after a failure, cancellation or pending rerun.
  const title = new RegExp(" " + pr.number + " @ ([a-f0-9]{40})$");
  const run = runs.find(r => r.event === "pull_request" && r.head_sha === head &&
    r.head_repository?.full_name === repo && r.path === ".github/workflows/" + workflow &&
    title.test(r.display_title));
  if (run?.conclusion !== "success") return;
  // The run title records github.sha, the PR test merge, not the unmerged head SHA in the runs API.
  const tested = title.exec(run.display_title)?.[1];
  if (!tested) return;
  const merge = api("git/commits/" + tested);
  if (merge.parents[1]?.sha !== head || merge.tree.sha !== api("git/commits/" + sha).tree.sha) return;
  return run.html_url;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { GITHUB_REPOSITORY: repo, GITHUB_SHA: sha, WORKFLOW_FILE: file, GITHUB_OUTPUT: output } = process.env;
  const api = path => JSON.parse(execFileSync("gh", ["api", "repos/" + repo + "/" + path], { encoding: "utf8" }));
  let evidence;
  try { evidence = priorValidation(api, repo, sha, file); }
  catch { console.log("Could not confirm prior validation. Running the suite."); }
  if (evidence) console.log("Reusing " + file + " for the identical tree at " + evidence);
  appendFileSync(output, "validated=" + Boolean(evidence) + "\n");
}
