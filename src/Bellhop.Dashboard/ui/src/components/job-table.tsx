import { JobLink } from "@/components/job-link";
import { ProgressBar } from "@/components/progress-bar";
import { StateBadge } from "@/components/state-badge";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import type { JobSummary } from "@/lib/api";
import { formatUtc } from "@/lib/format";

export function JobTable({ jobs, caption }: { jobs: JobSummary[]; caption: string }) {
  return (
    <Table data-testid="jobs-table">
      <TableCaption className="sr-only">{caption}</TableCaption>
      <TableHeader>
        <TableRow>
          <TableHead scope="col">Id</TableHead>
          <TableHead scope="col">Name</TableHead>
          <TableHead scope="col">Queue</TableHead>
          <TableHead scope="col">State</TableHead>
          <TableHead scope="col">Attempt</TableHead>
          <TableHead scope="col">Progress</TableHead>
          <TableHead scope="col">Created</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {jobs.map((job) => (
          <TableRow key={job.id} data-job-id={job.id}>
            <TableCell className="font-mono">
              <JobLink id={job.id} />
            </TableCell>
            <TableCell>{job.name}</TableCell>
            <TableCell>{job.queue}</TableCell>
            <TableCell>
              <StateBadge state={job.state} />
            </TableCell>
            <TableCell className="tabular-nums">
              {job.attempt} / {job.maxAttempts}
            </TableCell>
            <TableCell data-testid="jobs-progress">
              {job.progress === null ? (
                <span className="text-muted-foreground">None</span>
              ) : (
                <ProgressBar
                  fraction={job.progress.fraction}
                  testId="jobs-progress-bar"
                  label={`Progress of job ${job.id}`}
                  className="w-40"
                />
              )}
            </TableCell>
            <TableCell>
              <time dateTime={job.createdAt}>{formatUtc(job.createdAt)}</time>
            </TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  );
}
