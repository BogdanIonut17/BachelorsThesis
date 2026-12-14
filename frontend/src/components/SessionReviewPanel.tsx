import { useMemo, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { evaluateAlignment, getFrameUrl, getVideoUrl } from '../api';
import type {
    AlignedEventMatch,
    AlgorithmMetrics,
    AlignmentEvaluationReport,
    AlignmentEvaluationRequest,
    AlignmentMethod,
    GroundTruthPair,
    SessionArtifactsDto,
    TechnicalEventCategory,
} from '../types';
import { parseOffset } from '../validation';

interface SessionReviewPanelProps {
    sessionId: string;
    artifacts: SessionArtifactsDto;
    onManualOffsetApplied?: (offsetSeconds: number) => Promise<void>;
    onEvaluateAlignment?: (request: AlignmentEvaluationRequest) => Promise<AlignmentEvaluationReport>;
}

type EventFilter = 'anchorable' | 'all';

const CATEGORY_STYLES: Record<TechnicalEventCategory, string> = {
    Command: 'bg-indigo-100 text-indigo-800',
    Build: 'bg-sky-100 text-sky-800',
    Container: 'bg-cyan-100 text-cyan-800',
    Error: 'bg-red-100 text-red-800',
    ExitCode: 'bg-amber-100 text-amber-800',
    Output: 'bg-slate-100 text-slate-700',
};

const METHOD_LABELS: Record<AlignmentMethod, string> = {
    AutomaticDtw: 'Automatic DTW',
    ManualOffset: 'Manual Offset',
    FallbackUncalibrated: 'Fallback (Uncalibrated)',
};

const messageOf = (error: unknown): string => (error instanceof Error ? error.message : 'Unexpected error.');

export const formatTimestamp = (seconds: number): string => {
    const total = Math.max(0, Math.floor(seconds));
    const minutes = Math.floor(total / 60);
    const rest = total % 60;
    return `${String(minutes).padStart(2, '0')}:${String(rest).padStart(2, '0')}`;
};

const formatSignedOffset = (seconds: number): string => {
    const sign = seconds > 0 ? '+' : '';
    return `${sign}${seconds.toFixed(2)}s`;
};

const parseGroundTruthJson = (raw: string): GroundTruthPair[] | string => {
    if (raw.trim() === '') {
        return 'Enter a JSON array of ground-truth event pairs.';
    }

    let parsed: unknown;
    try {
        parsed = JSON.parse(raw);
    } catch {
        return 'Ground truth must be valid JSON.';
    }

    if (!Array.isArray(parsed) || parsed.length === 0) {
        return 'Ground truth must be a non-empty JSON array.';
    }

    const pairs: GroundTruthPair[] = [];
    for (let i = 0; i < parsed.length; i++) {
        const item = parsed[i];
        if (!item || typeof item !== 'object') {
            return `Item ${i + 1} must be an object with eventIndex and groundTruthVideoSeconds.`;
        }

        const candidate = item as Record<string, unknown>;
        const eventIndex = candidate.eventIndex;
        const videoSeconds = candidate.groundTruthVideoSeconds;

        if (typeof eventIndex !== 'number' || !Number.isInteger(eventIndex) || eventIndex < 0) {
            return `Item ${i + 1} has an invalid eventIndex.`;
        }

        if (typeof videoSeconds !== 'number' || !Number.isFinite(videoSeconds) || videoSeconds < 0) {
            return `Item ${i + 1} has an invalid groundTruthVideoSeconds.`;
        }

        pairs.push({ eventIndex, groundTruthVideoSeconds: videoSeconds });
    }

    return pairs;
};

export default function SessionReviewPanel({
    sessionId,
    artifacts,
    onManualOffsetApplied,
    onEvaluateAlignment,
}: SessionReviewPanelProps) {
    const videoRef = useRef<HTMLVideoElement>(null);
    const [filter, setFilter] = useState<EventFilter>('anchorable');

    const [recalibrateText, setRecalibrateText] = useState('');
    const [recalibrateError, setRecalibrateError] = useState<string | null>(null);
    const [isRecalibrating, setIsRecalibrating] = useState(false);

    const [groundTruthText, setGroundTruthText] = useState('');
    const [toleranceText, setToleranceText] = useState('2.0');
    const [evaluationError, setEvaluationError] = useState<string | null>(null);
    const [isEvaluating, setIsEvaluating] = useState(false);
    const [evaluationReport, setEvaluationReport] = useState<AlignmentEvaluationReport | null>(null);

    const { video, frames, audioIntervals, technicalEvents, appliedReferenceOffsetSeconds, alignment } = artifacts;
    const offset = appliedReferenceOffsetSeconds ?? 0;

    const visibleEvents = useMemo(
        () => (filter === 'anchorable' ? technicalEvents.filter((event) => event.isAnchorable) : technicalEvents),
        [filter, technicalEvents],
    );

    const matchByEventIndex = useMemo(() => {
        const map = new Map<number, AlignedEventMatch>();
        if (alignment) {
            for (const match of alignment.matches) {
                map.set(match.eventIndex, match);
            }
        }
        return map;
    }, [alignment]);

    const seekTo = (seconds: number) => {
        if (videoRef.current) {
            videoRef.current.currentTime = Math.max(0, seconds);
        }
    };

    const handleRecalibrate = async (event: FormEvent<HTMLFormElement>) => {
        event.preventDefault();
        const value = parseOffset(recalibrateText);
        if (value === undefined || value === null) {
            setRecalibrateError('Enter a valid reference offset in seconds.');
            return;
        }

        if (!onManualOffsetApplied) {
            return;
        }

        setRecalibrateError(null);
        setIsRecalibrating(true);
        try {
            await onManualOffsetApplied(value);
            setRecalibrateText('');
        } catch (error) {
            setRecalibrateError(messageOf(error));
        } finally {
            setIsRecalibrating(false);
        }
    };

    const handleRunEvaluation = async (event: FormEvent<HTMLFormElement>) => {
        event.preventDefault();

        const parsedTruth = parseGroundTruthJson(groundTruthText);
        if (typeof parsedTruth === 'string') {
            setEvaluationError(parsedTruth);
            return;
        }

        const tolerance = Number(toleranceText.trim());
        if (!Number.isFinite(tolerance) || tolerance <= 0) {
            setEvaluationError('Tolerance must be a positive number of seconds.');
            return;
        }

        setEvaluationError(null);
        setIsEvaluating(true);
        try {
            const request: AlignmentEvaluationRequest = {
                groundTruth: parsedTruth,
                toleranceSeconds: tolerance,
            };
            const report = onEvaluateAlignment
                ? await onEvaluateAlignment(request)
                : await evaluateAlignment(sessionId, request);
            setEvaluationReport(report);
        } catch (error) {
            setEvaluationError(messageOf(error));
        } finally {
            setIsEvaluating(false);
        }
    };

    const duration = video.durationSeconds > 0 ? video.durationSeconds : 1;

    const evaluationRows: Array<{ label: string; metrics: AlgorithmMetrics }> = evaluationReport
        ? [
            { label: 'Proposed DTW', metrics: evaluationReport.proposedDtw },
            { label: 'Baseline Greedy OCR', metrics: evaluationReport.baselineGreedyOcr },
            { label: 'Baseline Raw Timestamp', metrics: evaluationReport.baselineRawTimestamp },
        ]
        : [];

    return (
        <section aria-label="Session review" className="flex flex-col gap-6 rounded-lg border border-slate-200 bg-white p-4">
            <h2 className="text-lg font-semibold text-slate-900">Review</h2>

            <video
                ref={videoRef}
                data-testid="review-video"
                controls
                preload="metadata"
                src={getVideoUrl(sessionId)}
                className="w-full rounded-md bg-black"
            />

            <dl aria-label="Video metadata" className="grid grid-cols-2 gap-x-4 gap-y-1 text-sm sm:grid-cols-4">
                <div>
                    <dt className="text-slate-500">Duration</dt>
                    <dd data-testid="meta-duration" className="font-medium text-slate-900">
                        {formatTimestamp(video.durationSeconds)}
                    </dd>
                </div>
                <div>
                    <dt className="text-slate-500">Resolution</dt>
                    <dd data-testid="meta-resolution" className="font-medium text-slate-900">
                        {video.width}×{video.height}
                    </dd>
                </div>
                <div>
                    <dt className="text-slate-500">Frame rate</dt>
                    <dd data-testid="meta-fps" className="font-medium text-slate-900">
                        {video.frameRate.toFixed(2)} fps
                    </dd>
                </div>
                <div>
                    <dt className="text-slate-500">Audio</dt>
                    <dd data-testid="meta-audio" className="font-medium text-slate-900">
                        {video.hasAudio ? 'Audio track present' : 'No audio track'}
                    </dd>
                </div>
            </dl>

            {alignment && (
                <section aria-label="Alignment status" className="flex flex-col gap-3 rounded-md border border-slate-200 bg-slate-50 p-3">
                    <div className="flex flex-wrap items-center justify-between gap-2">
                        <h3 className="text-sm font-semibold text-slate-800">Temporal alignment</h3>
                        <span
                            data-testid="alignment-reliability"
                            className={`rounded-full px-2.5 py-0.5 text-xs font-medium ${alignment.isReliable ? 'bg-emerald-100 text-emerald-800' : 'bg-amber-100 text-amber-800'
                                }`}
                        >
                            {alignment.isReliable ? 'Reliable' : 'Needs calibration'}
                        </span>
                    </div>

                    <dl className="grid grid-cols-2 gap-x-4 gap-y-1 text-sm sm:grid-cols-4">
                        <div>
                            <dt className="text-slate-500">Method</dt>
                            <dd data-testid="alignment-method" className="font-medium text-slate-900">
                                {METHOD_LABELS[alignment.method]}
                            </dd>
                        </div>
                        <div>
                            <dt className="text-slate-500">Estimated offset</dt>
                            <dd data-testid="alignment-offset" className="font-medium tabular-nums text-slate-900">
                                {formatSignedOffset(alignment.estimatedOffsetSeconds)}
                            </dd>
                        </div>
                        <div>
                            <dt className="text-slate-500">Confidence</dt>
                            <dd data-testid="alignment-confidence" className="font-medium tabular-nums text-slate-900">
                                {Math.round(alignment.confidenceScore * 100)}%
                            </dd>
                        </div>
                        <div>
                            <dt className="text-slate-500">Processing time</dt>
                            <dd data-testid="alignment-time" className="font-medium tabular-nums text-slate-900">
                                {alignment.processingTimeMs} ms
                            </dd>
                        </div>
                    </dl>

                    {!alignment.isReliable ? (
                        <div role="alert" className="rounded-md border border-amber-300 bg-amber-50 p-3">
                            <p className="text-sm text-amber-900">
                                {alignment.warningMessage ?? 'Automatic alignment is unreliable. Provide a manual reference offset.'}
                            </p>
                            <form onSubmit={handleRecalibrate} noValidate className="mt-3 flex flex-wrap items-end gap-3">
                                <div className="flex flex-col gap-1">
                                    <label htmlFor="recalibrate-offset" className="text-xs font-medium text-amber-900">
                                        Reference offset (seconds)
                                    </label>
                                    <input
                                        id="recalibrate-offset"
                                        type="number"
                                        step="any"
                                        inputMode="decimal"
                                        value={recalibrateText}
                                        disabled={isRecalibrating}
                                        onChange={(event) => setRecalibrateText(event.target.value)}
                                        placeholder="e.g. 8.0"
                                        className="w-40 rounded-md border border-amber-300 bg-white px-2.5 py-1.5 text-sm focus:border-amber-500 focus:outline-none disabled:opacity-50"
                                    />
                                </div>
                                <button
                                    type="submit"
                                    disabled={isRecalibrating || recalibrateText.trim() === ''}
                                    className="rounded-md bg-amber-700 px-3.5 py-1.5 text-sm font-semibold text-white hover:bg-amber-600 disabled:cursor-not-allowed disabled:bg-slate-300"
                                >
                                    {isRecalibrating ? 'Recalibrating…' : 'Recalibrate'}
                                </button>
                            </form>
                            {recalibrateError && (
                                <p role="alert" className="mt-2 text-xs text-red-700">
                                    {recalibrateError}
                                </p>
                            )}
                        </div>
                    ) : (
                        alignment.warningMessage && (
                            <p role="status" className="text-xs text-amber-800">
                                {alignment.warningMessage}
                            </p>
                        )
                    )}
                </section>
            )}

            <div className="flex flex-col gap-2">
                <h3 className="text-sm font-semibold text-slate-800">Audio activity</h3>
                {audioIntervals.length > 0 ? (
                    <div role="group" aria-label="Audio activity timeline" className="flex h-6 w-full overflow-hidden rounded-md border border-slate-200">
                        {audioIntervals.map((interval) => {
                            const label = `${interval.isActive ? 'Active' : 'Silent'} audio ${formatTimestamp(interval.startSeconds)} to ${formatTimestamp(interval.endSeconds)}`;
                            return (
                                <button
                                    key={`${interval.startSeconds}-${interval.endSeconds}`}
                                    type="button"
                                    aria-label={label}
                                    title={label}
                                    onClick={() => seekTo(interval.startSeconds)}
                                    style={{ width: `${((interval.endSeconds - interval.startSeconds) / duration) * 100}%` }}
                                    className={`h-full ${interval.isActive ? 'bg-emerald-500 hover:bg-emerald-400' : 'bg-slate-200 hover:bg-slate-300'}`}
                                />
                            );
                        })}
                    </div>
                ) : (
                    <p className="text-sm text-slate-500">No audio activity data (the recording has no audio track).</p>
                )}
            </div>

            <div className="flex flex-col gap-2">
                <h3 className="text-sm font-semibold text-slate-800">Extracted keyframes</h3>
                <ul aria-label="Extracted keyframes" className="flex gap-3 overflow-x-auto pb-2">
                    {frames.map((frame) => (
                        <li key={frame.fileName} className="shrink-0">
                            <button
                                type="button"
                                onClick={() => seekTo(frame.timestampSeconds)}
                                className="flex flex-col items-center gap-1 rounded-md border border-slate-200 p-1 hover:border-indigo-400"
                            >
                                <img
                                    src={getFrameUrl(sessionId, frame.fileName)}
                                    alt={`Frame at ${formatTimestamp(frame.timestampSeconds)}`}
                                    loading="lazy"
                                    className="h-20 w-36 rounded object-cover"
                                />
                                <span className="text-xs tabular-nums text-slate-600">{formatTimestamp(frame.timestampSeconds)}</span>
                            </button>
                        </li>
                    ))}
                </ul>
            </div>

            <div className="flex flex-col gap-2">
                <div className="flex flex-wrap items-center justify-between gap-2">
                    <h3 className="text-sm font-semibold text-slate-800">Technical events</h3>
                    <div role="group" aria-label="Event filter" className="inline-flex overflow-hidden rounded-md border border-slate-300 text-sm">
                        <button
                            type="button"
                            aria-pressed={filter === 'anchorable'}
                            onClick={() => setFilter('anchorable')}
                            className={`px-3 py-1 ${filter === 'anchorable' ? 'bg-indigo-600 text-white' : 'bg-white text-slate-700'}`}
                        >
                            Anchorable only
                        </button>
                        <button
                            type="button"
                            aria-pressed={filter === 'all'}
                            onClick={() => setFilter('all')}
                            className={`px-3 py-1 ${filter === 'all' ? 'bg-indigo-600 text-white' : 'bg-white text-slate-700'}`}
                        >
                            All events
                        </button>
                    </div>
                </div>
                {!alignment && offset !== 0 && (
                    <p className="text-xs text-slate-500">
                        Event timestamps are shifted by the reference offset of {offset}s when seeking the video.
                    </p>
                )}
                {visibleEvents.length === 0 ? (
                    <p className="text-sm text-slate-500">No events to show.</p>
                ) : (
                    <ul aria-label="Technical events" className="max-h-72 divide-y divide-slate-100 overflow-y-auto rounded-md border border-slate-200">
                        {visibleEvents.map((event) => {
                            const match = matchByEventIndex.get(event.index);
                            const seekSeconds = match ? match.alignedVideoSeconds : event.timestampSeconds + offset;
                            const displaySeconds = match ? match.alignedVideoSeconds : event.timestampSeconds;
                            const matchTitle = match?.isMatched
                                ? `Matched ${match.matchedFrameFileName ?? 'frame'} (log ${formatTimestamp(event.timestampSeconds)}, residual ${formatSignedOffset(match.temporalResidualSeconds)})`
                                : undefined;

                            return (
                                <li key={event.index}>
                                    <button
                                        type="button"
                                        title={matchTitle}
                                        onClick={() => seekTo(seekSeconds)}
                                        className="flex w-full items-start gap-3 px-3 py-2 text-left hover:bg-slate-50"
                                    >
                                        <span className={`shrink-0 rounded px-2 py-0.5 text-xs font-medium ${CATEGORY_STYLES[event.category]}`}>
                                            {event.category}
                                        </span>
                                        <span className="shrink-0 text-xs tabular-nums text-slate-500">
                                            {formatTimestamp(displaySeconds)}
                                        </span>
                                        {match?.isMatched && (
                                            <span
                                                data-testid={`similarity-badge-${event.index}`}
                                                className="shrink-0 rounded bg-emerald-100 px-1.5 py-0.5 text-xs font-medium tabular-nums text-emerald-800"
                                            >
                                                {Math.round(match.similarityScore * 100)}%
                                            </span>
                                        )}
                                        <code className="min-w-0 flex-1 truncate font-mono text-xs text-slate-800">{event.text}</code>
                                    </button>
                                </li>
                            );
                        })}
                    </ul>
                )}
            </div>

            <details className="rounded-md border border-slate-200 bg-slate-50 p-3">
                <summary className="cursor-pointer text-sm font-semibold text-slate-800">
                    Experimental Alignment Evaluation
                </summary>
                <form onSubmit={handleRunEvaluation} noValidate className="mt-3 flex flex-col gap-3">
                    <div className="flex flex-col gap-1">
                        <label htmlFor="ground-truth-json" className="text-xs font-medium text-slate-700">
                            Ground-truth JSON
                        </label>
                        <textarea
                            id="ground-truth-json"
                            rows={4}
                            value={groundTruthText}
                            disabled={isEvaluating}
                            onChange={(event) => setGroundTruthText(event.target.value)}
                            placeholder='[{"eventIndex": 0, "groundTruthVideoSeconds": 12.0}]'
                            className="w-full rounded-md border border-slate-300 bg-white p-2 font-mono text-xs focus:border-indigo-500 focus:outline-none disabled:opacity-50"
                        />
                    </div>

                    <div className="flex flex-wrap items-end gap-3">
                        <div className="flex flex-col gap-1">
                            <label htmlFor="evaluation-tolerance" className="text-xs font-medium text-slate-700">
                                Tolerance (seconds)
                            </label>
                            <input
                                id="evaluation-tolerance"
                                type="number"
                                step="any"
                                min="0.1"
                                inputMode="decimal"
                                value={toleranceText}
                                disabled={isEvaluating}
                                onChange={(event) => setToleranceText(event.target.value)}
                                className="w-32 rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm focus:border-indigo-500 focus:outline-none disabled:opacity-50"
                            />
                        </div>

                        <button
                            type="submit"
                            disabled={isEvaluating}
                            className="rounded-md bg-indigo-600 px-4 py-1.5 text-sm font-semibold text-white hover:bg-indigo-500 disabled:cursor-not-allowed disabled:bg-slate-300"
                        >
                            {isEvaluating ? 'Evaluating…' : 'Run Evaluation'}
                        </button>
                    </div>

                    {evaluationError && (
                        <p role="alert" className="text-xs text-red-700">
                            {evaluationError}
                        </p>
                    )}
                </form>

                {evaluationReport && (
                    <div className="mt-4 flex flex-col gap-2">
                        <p className="text-xs text-slate-600">
                            Evaluated {evaluationReport.evaluatedEventCount} event(s) at ±{evaluationReport.toleranceSeconds}s tolerance.
                        </p>
                        <div className="overflow-x-auto">
                            <table aria-label="Alignment evaluation comparison" className="w-full text-left text-xs">
                                <thead>
                                    <tr className="border-b border-slate-300 text-slate-700">
                                        <th scope="col" className="py-1.5 pr-3 font-semibold">Algorithm</th>
                                        <th scope="col" className="py-1.5 pr-3 font-semibold">MAE (s)</th>
                                        <th scope="col" className="py-1.5 pr-3 font-semibold">Median (s)</th>
                                        <th scope="col" className="py-1.5 pr-3 font-semibold">Max (s)</th>
                                        <th scope="col" className="py-1.5 pr-3 font-semibold">Accuracy</th>
                                        <th scope="col" className="py-1.5 pr-3 font-semibold">Matched</th>
                                        <th scope="col" className="py-1.5 font-semibold">Time</th>
                                    </tr>
                                </thead>
                                <tbody className="divide-y divide-slate-200 tabular-nums">
                                    {evaluationRows.map(({ label, metrics }) => (
                                        <tr key={metrics.algorithmName}>
                                            <td className="py-1.5 pr-3 font-medium text-slate-900">{label}</td>
                                            <td className="py-1.5 pr-3">{metrics.meanAbsoluteErrorSeconds.toFixed(2)}</td>
                                            <td className="py-1.5 pr-3">{metrics.medianAbsoluteErrorSeconds.toFixed(2)}</td>
                                            <td className="py-1.5 pr-3">{metrics.maxErrorSeconds.toFixed(2)}</td>
                                            <td className="py-1.5 pr-3">{metrics.withinTolerancePercent.toFixed(1)}%</td>
                                            <td className="py-1.5 pr-3">{metrics.matchedEventPercent.toFixed(1)}%</td>
                                            <td className="py-1.5">{metrics.processingTimeMs} ms</td>
                                        </tr>
                                    ))}
                                </tbody>
                            </table>
                        </div>
                    </div>
                )}
            </details>
        </section>
    );
}