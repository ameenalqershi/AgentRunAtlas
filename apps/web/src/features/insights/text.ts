import { words } from '../../ui/format';

/** Stable codes of the host in plain words. An unknown code is still shown, so a newer host is readable. */
const TEXT: Record<string, string> = {
  concurrentWrites: 'Two sessions wrote the same files',
  duplicatedWork: 'Two sessions may be doing the same work',
  branchOverlap: 'Two branches changed the same files',
  unmergedFile: 'Git reports an unresolved merge',
  noRepository: 'This project is not a Git repository.',
  noCommit: 'The repository has no commit yet.',
  noBase: 'There is no earlier commit to compare with.',
  unavailable: 'Git data is not available now.',
  someFilesHaveNoKnownName: 'some written files have no known name',
  oldWorkWasCompacted: 'details of old work were removed by retention',
  gitIsUnavailable: 'Git could not be read',
  shellCommandsDoNotReportFiles: 'shell commands do not say which files they changed',
  symbols: 'Symbols compared',
  notSupported: 'Only the file is listed; symbols are read for C#',
  tooLarge: 'Too large to compare',
  unreadable: 'Not readable as text',
  checkPassed: 'Check passed', checkFailed: 'Check failed', checkPending: 'Check is not finished', checkUnknown: 'Check has no clear result',
  checkMissing: 'No check for this commit', checkOnlyReported: 'Check was only reported, not verified',
  reviewApproved: 'Independent review approved', reviewRequestsChanges: 'Review asks for changes', reviewMissing: 'No independent review',
  reviewOnlyReported: 'Review was only reported, not verified', reviewNotIndependent: 'Reviewer is not known to be independent',
  artifactRecorded: 'Artifact digest recorded', artifactMissing: 'No measured artifact digest', artifactDigestsDiffer: 'Artifact digests differ',
};
export const say = (code: string): string => TEXT[code] ?? words(code);
